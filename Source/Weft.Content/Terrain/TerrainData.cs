using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.FileSystem;

namespace Weft.Content.Terrain;

/// <summary>A rectangle of samples (or pixels) of a terrain's maps: the one at column <see cref="X"/>, row <see cref="Z"/>, <see cref="Width"/> across and <see cref="Height"/> down.</summary>
/// <param name="X">The first column.</param>
/// <param name="Z">The first row.</param>
/// <param name="Width">How many columns.</param>
/// <param name="Height">How many rows.</param>
public readonly record struct TerrainRect(int X, int Z, int Width, int Height)
{
    /// <summary>The rectangle that covers nothing.</summary>
    public static TerrainRect Empty => default;

    /// <summary>Whether the rectangle has no samples.</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>The first column past the rectangle.</summary>
    public int Right => X + Width;

    /// <summary>The first row past the rectangle.</summary>
    public int Bottom => Z + Height;

    /// <summary>The smallest rectangle that holds both (an empty one adds nothing).</summary>
    public static TerrainRect Union(TerrainRect a, TerrainRect b)
    {
        if (a.IsEmpty)
        {
            return b;
        }

        if (b.IsEmpty)
        {
            return a;
        }

        int x = Math.Min(a.X, b.X);
        int z = Math.Min(a.Z, b.Z);
        return new TerrainRect(x, z, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - z);
    }
}

/// <summary>Where a ray met a terrain (<see cref="TerrainData.Raycast"/>), in the terrain's local space: metres from its -x/-z corner, and height in metres.</summary>
/// <param name="Distance">How far along the ray (which has unit length) the hit is.</param>
/// <param name="Position">The point of the hit.</param>
/// <param name="Normal">The unit normal of the triangle that was hit, pointing up.</param>
/// <param name="CellX">The column of the grid cell that holds the triangle.</param>
/// <param name="CellZ">The row of the grid cell that holds the triangle.</param>
public readonly record struct TerrainHit(float Distance, Vector3 Position, Vector3 Normal, int CellX, int CellZ);

/// <summary>An image that belongs to a terrain: the weights of up to four layers (4 channels, RGBA) or the holes (1 channel), of any size up to <see cref="MaxSide"/> pixels a side, row 0 at the terrain's -z edge.</summary>
public sealed class TerrainMap
{
    /// <summary>The most pixels along a side of a map: one for each height of the largest ground (<see cref="TerrainAsset.MaxSamples"/>).</summary>
    public const int MaxSide = TerrainAsset.MaxSamples;

    /// <summary>Makes a map of <paramref name="width"/> x <paramref name="height"/> pixels with <paramref name="channels"/> bytes each.</summary>
    /// <param name="width">The width in pixels, 1 to <see cref="MaxSide"/>.</param>
    /// <param name="height">The height in pixels, 1 to <see cref="MaxSide"/>.</param>
    /// <param name="channels">1 (holes) or 4 (weights).</param>
    /// <param name="pixels">The bytes, row by row; <c>width * height * channels</c> of them.</param>
    /// <exception cref="ArgumentException">A size or the number of bytes is wrong.</exception>
    public TerrainMap(int width, int height, int channels, byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width is < 1 or > MaxSide || height is < 1 or > MaxSide)
        {
            throw new ArgumentException($"A terrain map is 1 to {MaxSide} pixels a side, not {width}x{height}.");
        }

        if (channels is not (1 or 4))
        {
            throw new ArgumentException($"A terrain map has 1 or 4 channels, not {channels}.", nameof(channels));
        }

        if (pixels.Length != width * height * channels)
        {
            throw new ArgumentException($"{width}x{height} pixels of {channels} byte(s) need {width * height * channels} bytes, got {pixels.Length}.", nameof(pixels));
        }

        Width = width;
        Height = height;
        Channels = channels;
        Pixels = pixels;
    }

    /// <summary>The width in pixels.</summary>
    public int Width { get; }

    /// <summary>The height in pixels.</summary>
    public int Height { get; }

    /// <summary>The bytes of a pixel: 4 for the weights of layers (red is the first layer), 1 for holes.</summary>
    public int Channels { get; }

    /// <summary>The pixels row by row (<see cref="Channels"/> bytes each). Written through <see cref="TerrainData"/>, which keeps track of what changed.</summary>
    public byte[] Pixels { get; }
}

/// <summary>
/// The ground of a terrain in memory: its heights as 16-bit numbers (<c>0</c> is <see cref="MinHeight"/> and <c>65535</c> is <see cref="MaxHeight"/>), the maps of layer weights and holes, and a tree of the lowest and
/// highest height of every patch for choosing what to draw and for casting rays. Everything that is not tied to a GPU or a physics body lives here, so that the renderer, the physics, scripts and the editor read the same ground.
/// <para>
/// Space: a terrain is a square in x and z whose -x/-z corner is its origin; <c>x</c> and <c>z</c> in the methods are metres from that corner, and a height is metres. Sample <c>(i, j)</c> of the heightmap is at
/// <c>(i, j) * <see cref="CellSize"/></c>; row 0 of every map is at the -z edge and column 0 at the -x edge. Between four samples the ground is two triangles split along the line from <c>(i, j)</c> to <c>(i + 1, j + 1)</c>,
/// the way the physics height field splits it. <see cref="HeightAt"/> is bilinear between the samples, so it differs from the triangles (and a ray cast) by less than a cell's worth of curvature.
/// </para>
/// <para>
/// The tree: patches of <see cref="LeafQuads"/> x <see cref="LeafQuads"/> quads (level 0) are joined four at a time up to one patch for the whole terrain; each node keeps the least and the most height of the samples
/// under it (a patch's border samples count for both patches that share them). Edits (<see cref="SetHeights"/>, <see cref="SetSplat"/>, <see cref="SetHoles"/>) change the tree for the patches they touch only, grow
/// <see cref="DirtyHeights"/>, count a <see cref="Revision"/> and remember what <see cref="Save"/> has to write. Not safe to use from several threads at once.
/// </para>
/// </summary>
public sealed class TerrainData
{
    /// <summary>The quads along a side of a leaf patch of the tree (and so of a patch the renderer draws at its finest level).</summary>
    public const int LeafQuads = 32;

    private readonly ushort[] _heights;
    private readonly List<TerrainMap> _splats;
    private readonly bool[] _splatModified = new bool[2];
    private readonly ushort[][] _min;
    private readonly ushort[][] _max;
    private bool _heightsModified;
    private bool _holesModified;
    private readonly List<(int Revision, TerrainRect Rect)> _heightEdits = [];

    /// <summary>How many of the latest edits of the heights <see cref="HeightsChangedSince"/> remembers.</summary>
    private const int HeightEditLog = 256;

    /// <summary>
    /// Makes the ground of <paramref name="asset"/> from its maps. The heights are taken as they are (not copied).
    /// </summary>
    /// <param name="asset">The document: size, number of samples, height range, layers and the number of splat maps and whether there are holes.</param>
    /// <param name="heights">The heights, <see cref="TerrainAsset.Samples"/> squared, row 0 first; 0 is the lowest height of the range and 65535 the highest.</param>
    /// <param name="splats">The splat maps (RGBA), one for each <c>&lt;Splat/&gt;</c> of the document, or fewer: a missing map stands for none.</param>
    /// <param name="holes">The map of holes (one channel), or null.</param>
    /// <exception cref="ArgumentException">The number of heights is not <c>samples * samples</c>, or a map has the wrong number of channels or there are more than two splat maps.</exception>
    public TerrainData(TerrainAsset asset, ushort[] heights, IReadOnlyList<TerrainMap>? splats = null, TerrainMap? holes = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(heights);
        if (!TerrainAsset.IsValidSamples(asset.Samples))
        {
            throw new ArgumentException($"{asset.Samples} is not a number of samples a terrain can have.", nameof(asset));
        }

        if (heights.Length != asset.Samples * asset.Samples)
        {
            throw new ArgumentException($"{asset.Samples}x{asset.Samples} samples need {asset.Samples * asset.Samples} heights, got {heights.Length}.", nameof(heights));
        }

        if ((splats?.Count ?? 0) > 2 || splats?.Any(static s => s.Channels != 4) == true || holes is { Channels: not 1 })
        {
            throw new ArgumentException("A terrain has at most two splat maps of 4 channels and a map of holes of 1 channel.", nameof(splats));
        }

        Asset = asset;
        Size = asset.Size;
        Samples = asset.Samples;
        MinHeight = asset.MinHeight;
        MaxHeight = asset.MaxHeight;
        CellSize = asset.Size / (asset.Samples - 1);
        LayerCount = asset.Layers.Count;
        _heights = heights;
        _splats = [.. splats ?? []];
        Holes = holes;
        LeavesAcross = (Samples - 1) / LeafQuads;
        LevelCount = System.Numerics.BitOperations.Log2((uint)LeavesAcross) + 1;
        _min = new ushort[LevelCount][];
        _max = new ushort[LevelCount][];
        for (int level = 0; level < LevelCount; level++)
        {
            int across = LeavesAcross >> level;
            _min[level] = new ushort[across * across];
            _max[level] = new ushort[across * across];
        }

        for (int z = 0; z < LeavesAcross; z++)
        {
            for (int x = 0; x < LeavesAcross; x++)
            {
                RecomputeLeaf(x, z);
            }
        }

        for (int level = 1; level < LevelCount; level++)
        {
            int across = LeavesAcross >> level;
            for (int z = 0; z < across; z++)
            {
                for (int x = 0; x < across; x++)
                {
                    RecomputeParent(level, x, z);
                }
            }
        }
    }

    /// <summary>
    /// The document the ground was made from (its layers, file names and range). Edits to the ground do not change it, except that painting on a terrain that has no splat map (or no map of holes) gives it one
    /// (<see cref="EnsureSplatMap"/>, <see cref="EnsureHolesMap"/>), which names a new file in the document: <see cref="IsDocumentModified"/> says so.
    /// </summary>
    public TerrainAsset Asset { get; private set; }

    /// <summary>Whether <see cref="Asset"/> names a map it did not name when the ground was made or last <see cref="Save"/>d: the <c>.wter</c> file has to be written again (<c>Asset.ToXml()</c>) for the next load to find the map.</summary>
    public bool IsDocumentModified { get; private set; }

    /// <summary>The length of a side in metres.</summary>
    public float Size { get; }

    /// <summary>The heights along a side.</summary>
    public int Samples { get; }

    /// <summary>The height in metres of a sample of 0.</summary>
    public float MinHeight { get; }

    /// <summary>The height in metres of a sample of 65535.</summary>
    public float MaxHeight { get; }

    /// <summary>The metres between two neighbouring samples.</summary>
    public float CellSize { get; }

    /// <summary>How many layers the terrain has, 0 to <see cref="TerrainAsset.MaxLayers"/>; with none, the ground is all one unpainted layer 0.</summary>
    public int LayerCount { get; }

    /// <summary>The map of holes, or null when the terrain has none: a pixel of 0 is a hole.</summary>
    public TerrainMap? Holes { get; private set; }

    /// <summary>The splat maps: the weights of layers 0 to 3, and of 4 to 7.</summary>
    public IReadOnlyList<TerrainMap> Splats => _splats;

    /// <summary>The heights, row by row (index <c>z * Samples + x</c>). Change them through <see cref="SetHeights"/>, which keeps the tree and the dirty rectangle.</summary>
    public ReadOnlySpan<ushort> Heights => _heights;

    /// <summary>A number that goes up with every edit (heights, splat maps and holes): whatever was made from the ground (a physics body, a GPU texture) is out of date when it differs.</summary>
    public int Revision { get; private set; }

    /// <summary>How many edits changed the heights (<see cref="SetHeights"/>): what a GPU copy of the heights is out of date by when it differs. <see cref="Revision"/> counts every kind of edit.</summary>
    public int HeightsRevision { get; private set; }

    /// <summary>How many edits changed a splat map (<see cref="SetSplat"/>).</summary>
    public int SplatRevision { get; private set; }

    /// <summary>How many edits changed the map of holes (<see cref="SetHoles"/>).</summary>
    public int HolesRevision { get; private set; }

    /// <summary>The samples whose height changed since <see cref="TakeDirtyHeights"/> was last called (the rectangle that holds every edit; empty when none).</summary>
    public TerrainRect DirtyHeights { get; private set; }

    /// <summary>Whether a height, a splat map or the holes changed since the last <see cref="Save"/> (or since the ground was made).</summary>
    public bool IsModified => _heightsModified || _holesModified || _splatModified[0] || _splatModified[1];

    /// <summary>
    /// The rectangle that holds every change to the heights after the edit that made <see cref="HeightsRevision"/> equal <paramref name="heightsRevision"/>: empty when there is none, and null when it is not known (the
    /// edits since are more than the 256 that are remembered, or the revision is not one of this ground's). Unlike <see cref="DirtyHeights"/> nobody empties it, so any number of GPU copies can ask for what they are missing.
    /// </summary>
    /// <param name="heightsRevision">The <see cref="HeightsRevision"/> the copy was made at.</param>
    public TerrainRect? HeightsChangedSince(int heightsRevision)
    {
        if (heightsRevision == HeightsRevision)
        {
            return TerrainRect.Empty;
        }

        if (heightsRevision < 0 || heightsRevision > HeightsRevision || _heightEdits.Count == 0 || _heightEdits[0].Revision > heightsRevision + 1)
        {
            return null;
        }

        TerrainRect union = TerrainRect.Empty;
        foreach ((int revision, TerrainRect rect) in _heightEdits)
        {
            if (revision > heightsRevision)
            {
                union = TerrainRect.Union(union, rect);
            }
        }

        return union;
    }

    /// <summary>Returns <see cref="DirtyHeights"/> and empties it: what the one who uploads the heights to the GPU calls after it has.</summary>
    public TerrainRect TakeDirtyHeights()
    {
        TerrainRect dirty = DirtyHeights;
        DirtyHeights = TerrainRect.Empty;
        return dirty;
    }

    // ---- Making and saving -----------------------------------------------------------------------------------------------------------

    /// <summary>The ground of <paramref name="asset"/> with every height at <paramref name="height"/> metres (clamped to the range of the document), and no maps: what a new terrain is.</summary>
    /// <param name="asset">The document.</param>
    /// <param name="height">The height of the ground in metres.</param>
    public static TerrainData Flat(TerrainAsset asset, float height = 0f)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var heights = new ushort[asset.Samples * asset.Samples];
        Array.Fill(heights, ToRaw(asset, height));
        return new TerrainData(asset, heights);
    }

    /// <summary>The 16-bit number that stands for <paramref name="metres"/> in the range of <paramref name="asset"/> (clamped to it).</summary>
    public static ushort ToRaw(TerrainAsset asset, float metres)
    {
        ArgumentNullException.ThrowIfNull(asset);
        float t = (metres - asset.MinHeight) / (asset.MaxHeight - asset.MinHeight);
        return (ushort)Math.Round(Math.Clamp(t, 0f, 1f) * ushort.MaxValue);
    }

    /// <summary>Reads the terrain document at <paramref name="terrainPath"/> and its maps.</summary>
    /// <param name="files">Where the files are.</param>
    /// <param name="terrainPath">The virtual path of the <c>.wter</c> file.</param>
    /// <exception cref="ContentException">The document is wrong, or a map it names is missing, damaged or the wrong size (the message names the file).</exception>
    public static TerrainData Load(VirtualFileSystem files, string terrainPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(terrainPath);
        return Load(files, terrainPath, TerrainAsset.Load(files, terrainPath));
    }

    /// <summary>Reads the maps that <paramref name="asset"/> (read from <paramref name="terrainPath"/>) names.</summary>
    /// <param name="files">Where the files are.</param>
    /// <param name="terrainPath">The virtual path of the <c>.wter</c> file, which the map names are relative to.</param>
    /// <param name="asset">The document.</param>
    /// <exception cref="ContentException">A map it names is missing, damaged or the wrong size (the message names the file).</exception>
    public static TerrainData Load(VirtualFileSystem files, string terrainPath, TerrainAsset asset)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(terrainPath);
        ArgumentNullException.ThrowIfNull(asset);
        string heightsPath = TerrainAsset.MapPath(terrainPath, asset.HeightsFile);
        byte[] file = ReadMap(files, heightsPath, "heights");
        ushort[] heights;
        if (ImageDecoder.TryReadSize(file, out int width, out int height))
        {
            CheckHeightsSize(heightsPath, asset, width, height); // before it is decoded: a small file can say that it is a large image
        }

        if (Png16.IsSixteenBitGrey(file, out _, out _))
        {
            heights = Png16.Decode(heightsPath, file, out int w, out int h);
            CheckHeightsSize(heightsPath, asset, w, h);
        }
        else
        {
            // A heightmap of 8 bits (or grey with other channels): the grey is spread over the 16-bit range. Coarse, but what it is.
            byte[] rgba = ImageDecoder.DecodeRgba8(heightsPath, file, out int w, out int h);
            CheckHeightsSize(heightsPath, asset, w, h);
            heights = new ushort[w * h];
            for (int i = 0; i < heights.Length; i++)
            {
                heights[i] = (ushort)(rgba[i * 4] * 257);
            }
        }

        var splats = new List<TerrainMap>();
        foreach (string splat in asset.SplatFiles)
        {
            string path = TerrainAsset.MapPath(terrainPath, splat);
            byte[] pixels = DecodeMap(path, ReadMap(files, path, "splat"), out int w, out int h);
            splats.Add(new TerrainMap(w, h, 4, pixels));
        }

        TerrainMap? holes = null;
        if (asset.HolesFile is { } holesFile)
        {
            string path = TerrainAsset.MapPath(terrainPath, holesFile);
            byte[] rgba = DecodeMap(path, ReadMap(files, path, "holes"), out int w, out int h);
            var grey = new byte[w * h];
            for (int i = 0; i < grey.Length; i++)
            {
                grey[i] = rgba[i * 4];
            }

            holes = new TerrainMap(w, h, 1, grey);
        }

        return new TerrainData(asset, heights, splats, holes);
    }

    private static byte[] ReadMap(VirtualFileSystem files, string path, string what)
    {
        try
        {
            return files.ReadAllBytes(path);
        }
        catch (FileNotFoundException e)
        {
            throw new ContentException($"The {what} map '{path}' of the terrain does not exist.", e);
        }
        catch (DirectoryNotFoundException e)
        {
            throw new ContentException($"The {what} map '{path}' of the terrain does not exist.", e);
        }
    }

    // The weights and the holes may be of any size a map can have; one that says it is larger is not decoded.
    private static byte[] DecodeMap(string path, byte[] file, out int width, out int height)
    {
        if (ImageDecoder.TryReadSize(file, out int w, out int h) && (w > TerrainMap.MaxSide || h > TerrainMap.MaxSide))
        {
            throw new ContentException($"The map '{path}' of the terrain is {w}x{h} pixels: a map is at most {TerrainMap.MaxSide} pixels a side, one for each height of the largest terrain. Make the image smaller.");
        }

        return ImageDecoder.DecodeRgba8(path, file, out width, out height);
    }

    private static void CheckHeightsSize(string path, TerrainAsset asset, int width, int height)
    {
        if (width != asset.Samples || height != asset.Samples)
        {
            throw new ContentException($"The heightmap '{path}' is {width}x{height} pixels, but the terrain has {asset.Samples}x{asset.Samples} samples: resize the image or change samples in the .wter file.");
        }
    }

    /// <summary>
    /// Writes the maps that changed since the ground was made or last saved, to the files the document names (relative to <paramref name="terrainPath"/>): the heightmap as a 16-bit grey PNG, the splat maps as RGBA
    /// PNGs and the holes as a grey PNG. The document itself is not written. A map that did not change is left alone.
    /// </summary>
    /// <param name="files">Where to write (the files must be writable).</param>
    /// <param name="terrainPath">The virtual path of the <c>.wter</c> file.</param>
    /// <returns>The paths written.</returns>
    public IReadOnlyList<string> Save(VirtualFileSystem files, string terrainPath)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(terrainPath);
        var written = new List<string>();
        if (_heightsModified)
        {
            string path = TerrainAsset.MapPath(terrainPath, Asset.HeightsFile);
            files.WriteAllBytes(path, Png16.Encode(Samples, Samples, _heights));
            written.Add(path);
            _heightsModified = false;
        }

        for (int i = 0; i < _splats.Count && i < Asset.SplatFiles.Count; i++)
        {
            if (_splatModified[i])
            {
                string path = TerrainAsset.MapPath(terrainPath, Asset.SplatFiles[i]);
                files.WriteAllBytes(path, Png.Encode(_splats[i].Width, _splats[i].Height, _splats[i].Pixels));
                written.Add(path);
                _splatModified[i] = false;
            }
        }

        if (_holesModified && Holes is { } holes && Asset.HolesFile is { } holesFile)
        {
            string path = TerrainAsset.MapPath(terrainPath, holesFile);
            files.WriteAllBytes(path, Png.EncodeGrey(holes.Width, holes.Height, holes.Pixels));
            written.Add(path);
            _holesModified = false;
        }

        return written;
    }

    /// <summary>Says that the document was written (see <see cref="IsDocumentModified"/>): the caller wrote <c>Asset.ToXml()</c>.</summary>
    public void MarkDocumentSaved() => IsDocumentModified = false;

    /// <summary>
    /// Gives the ground the splat map <paramref name="map"/> if it has none (and the one before it, which the weights of layers 0 to 3 are in): a map of <paramref name="size"/> pixels a side with layer 0 at full weight (map 0)
    /// or every weight 0 (map 1). The document names the file <c>stem.splat.png</c> (<c>.splat2.png</c>), which <see cref="Save"/> writes. Does nothing for a map the ground has; counts as a change of the splat maps.
    /// </summary>
    /// <param name="map">0 or 1.</param>
    /// <param name="size">The pixels along a side of the new map, 1 to <see cref="TerrainMap.MaxSide"/>.</param>
    /// <param name="stem">The name of the document's file without its extension: the new file is named after it.</param>
    /// <exception cref="ArgumentOutOfRangeException">The map is not 0 or 1, or the size is not valid.</exception>
    public void EnsureSplatMap(int map, int size, string stem)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(map);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(map, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, TerrainMap.MaxSide);
        ArgumentException.ThrowIfNullOrEmpty(stem);
        while (_splats.Count <= map)
        {
            int index = _splats.Count;
            var pixels = new byte[size * size * 4];
            if (index == 0)
            {
                for (int i = 0; i < size * size; i++)
                {
                    pixels[i * 4] = 255;
                }
            }

            _splats.Add(new TerrainMap(size, size, 4, pixels));
            var files = new List<string>(Asset.SplatFiles);
            files.Add(stem + (index == 0 ? TerrainMaps.SplatSuffix : TerrainMaps.Splat2Suffix));
            Asset = Asset.With(files, Asset.HolesFile);
            IsDocumentModified = true;
            _splatModified[index] = true;
            SplatRevision++;
            Revision++;
        }
    }

    /// <summary>Gives the ground a map of holes if it has none: <paramref name="size"/> pixels a side, none of them a hole. The document names the file <c>stem.holes.png</c>. Does nothing when the ground has one.</summary>
    /// <param name="size">The pixels along a side, 1 to <see cref="TerrainMap.MaxSide"/>.</param>
    /// <param name="stem">The name of the document's file without its extension.</param>
    public void EnsureHolesMap(int size, string stem)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, TerrainMap.MaxSide);
        ArgumentException.ThrowIfNullOrEmpty(stem);
        if (Holes is not null)
        {
            return;
        }

        var pixels = new byte[size * size];
        Array.Fill(pixels, (byte)255);
        Holes = new TerrainMap(size, size, 1, pixels);
        Asset = Asset.With(Asset.SplatFiles, stem + TerrainMaps.HolesSuffix);
        IsDocumentModified = true;
        _holesModified = true;
        HolesRevision++;
        Revision++;
    }

    // ---- Heights -------------------------------------------------------------------------------------------------------------------

    /// <summary>The height in metres of a 16-bit height.</summary>
    public float ToMetres(ushort raw) => MinHeight + (raw * ((MaxHeight - MinHeight) / ushort.MaxValue));

    /// <summary>The 16-bit height that stands for <paramref name="metres"/> (clamped to the range of the terrain).</summary>
    public ushort ToRaw(float metres) => ToRaw(Asset, metres);

    /// <summary>The height in metres of sample (<paramref name="x"/>, <paramref name="z"/>), column and row.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The sample is outside the heightmap.</exception>
    public float HeightOfSample(int x, int z)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(z);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Samples);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(z, Samples);
        return ToMetres(_heights[(z * Samples) + x]);
    }

    /// <summary>The height of the ground at (<paramref name="x"/>, <paramref name="z"/>) metres from the -x/-z corner, bilinear between the four samples around it; a point outside the terrain has the height of the nearest point on its edge.</summary>
    public float HeightAt(float x, float z)
    {
        (int ix, int iz, float fx, float fz) = Cell(x, z);
        float h00 = _heights[(iz * Samples) + ix];
        float h10 = _heights[(iz * Samples) + ix + 1];
        float h01 = _heights[((iz + 1) * Samples) + ix];
        float h11 = _heights[((iz + 1) * Samples) + ix + 1];
        float raw = Lerp(Lerp(h00, h10, fx), Lerp(h01, h11, fx), fz);
        return MinHeight + (raw * ((MaxHeight - MinHeight) / ushort.MaxValue));
    }

    /// <summary>The unit normal of the ground at (<paramref name="x"/>, <paramref name="z"/>): from the slope of the bilinear surface, pointing up. Flat ground gives (0, 1, 0).</summary>
    public Vector3 NormalAt(float x, float z)
    {
        (int ix, int iz, float fx, float fz) = Cell(x, z);
        float scale = (MaxHeight - MinHeight) / ushort.MaxValue;
        float h00 = _heights[(iz * Samples) + ix] * scale;
        float h10 = _heights[(iz * Samples) + ix + 1] * scale;
        float h01 = _heights[((iz + 1) * Samples) + ix] * scale;
        float h11 = _heights[((iz + 1) * Samples) + ix + 1] * scale;
        float dx = Lerp(h10 - h00, h11 - h01, fz) / CellSize;
        float dz = Lerp(h01 - h00, h11 - h10, fx) / CellSize;
        return Vector3.Normalize(new Vector3(-dx, 1f, -dz));
    }

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);

    // The cell holding the point (clamped to the terrain) and where in it the point is, 0 to 1 in each direction.
    private (int X, int Z, float FractionX, float FractionZ) Cell(float x, float z)
    {
        float gx = Math.Clamp(float.IsNaN(x) ? 0f : x, 0f, Size) / CellSize;
        float gz = Math.Clamp(float.IsNaN(z) ? 0f : z, 0f, Size) / CellSize;
        int ix = Math.Min((int)gx, Samples - 2);
        int iz = Math.Min((int)gz, Samples - 2);
        return (ix, iz, gx - ix, gz - iz);
    }

    /// <summary>Copies the heights of <paramref name="rect"/> into <paramref name="values"/> (row by row).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is not inside the heightmap.</exception>
    /// <exception cref="ArgumentException"><paramref name="values"/> does not have <c>Width * Height</c> places.</exception>
    public void GetHeights(TerrainRect rect, Span<ushort> values)
    {
        CheckRect(rect, Samples, Samples);
        if (values.Length != rect.Width * rect.Height)
        {
            throw new ArgumentException($"A rectangle of {rect.Width}x{rect.Height} samples has {rect.Width * rect.Height} heights, not {values.Length}.", nameof(values));
        }

        for (int row = 0; row < rect.Height; row++)
        {
            _heights.AsSpan(((rect.Z + row) * Samples) + rect.X, rect.Width).CopyTo(values.Slice(row * rect.Width, rect.Width));
        }
    }

    /// <summary>
    /// Sets the heights of <paramref name="rect"/> (row by row): the tree is updated for the patches that touch it, the rectangle joins <see cref="DirtyHeights"/> and the next <see cref="Save"/> writes the heightmap.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is not inside the heightmap.</exception>
    /// <exception cref="ArgumentException"><paramref name="values"/> does not have <c>Width * Height</c> values.</exception>
    public void SetHeights(TerrainRect rect, ReadOnlySpan<ushort> values)
    {
        CheckRect(rect, Samples, Samples);
        if (values.Length != rect.Width * rect.Height)
        {
            throw new ArgumentException($"A rectangle of {rect.Width}x{rect.Height} samples has {rect.Width * rect.Height} heights, not {values.Length}.", nameof(values));
        }

        if (rect.IsEmpty)
        {
            return;
        }

        for (int row = 0; row < rect.Height; row++)
        {
            values.Slice(row * rect.Width, rect.Width).CopyTo(_heights.AsSpan(((rect.Z + row) * Samples) + rect.X, rect.Width));
        }

        // The leaves that hold a sample of the rectangle (a border sample is in the leaves on both sides), then the nodes above them.
        int x0 = rect.X == 0 ? 0 : (rect.X - 1) / LeafQuads;
        int x1 = Math.Min(LeavesAcross - 1, (rect.Right - 1) / LeafQuads);
        int z0 = rect.Z == 0 ? 0 : (rect.Z - 1) / LeafQuads;
        int z1 = Math.Min(LeavesAcross - 1, (rect.Bottom - 1) / LeafQuads);
        for (int z = z0; z <= z1; z++)
        {
            for (int x = x0; x <= x1; x++)
            {
                RecomputeLeaf(x, z);
            }
        }

        for (int level = 1; level < LevelCount; level++)
        {
            x0 >>= 1;
            x1 >>= 1;
            z0 >>= 1;
            z1 >>= 1;
            for (int z = z0; z <= z1; z++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    RecomputeParent(level, x, z);
                }
            }
        }

        DirtyHeights = TerrainRect.Union(DirtyHeights, rect);
        _heightsModified = true;
        HeightsRevision++;
        _heightEdits.Add((HeightsRevision, rect));
        if (_heightEdits.Count > HeightEditLog)
        {
            _heightEdits.RemoveAt(0);
        }

        Revision++;
    }

    private static void CheckRect(TerrainRect rect, int width, int height)
    {
        if (rect.Width < 0 || rect.Height < 0 || rect.X < 0 || rect.Z < 0 || rect.Right > width || rect.Bottom > height)
        {
            throw new ArgumentOutOfRangeException(nameof(rect), $"The rectangle ({rect.X}, {rect.Z}) {rect.Width}x{rect.Height} is not inside the {width}x{height} map.");
        }
    }

    // ---- Splat and holes ---------------------------------------------------------------------------------------------------------

    /// <summary>Sets the pixels of <paramref name="rect"/> (in pixels of the map, 4 bytes each, row by row) in splat map <paramref name="map"/>.</summary>
    /// <param name="map">0 for the weights of layers 0 to 3, 1 for layers 4 to 7; the map has to exist.</param>
    /// <param name="rect">The pixels.</param>
    /// <param name="rgba">The new pixels.</param>
    /// <exception cref="ArgumentOutOfRangeException">There is no such map, or the rectangle is not inside it.</exception>
    /// <exception cref="ArgumentException">The number of bytes is not <c>Width * Height * 4</c>.</exception>
    public void SetSplat(int map, TerrainRect rect, ReadOnlySpan<byte> rgba)
    {
        if ((uint)map >= (uint)_splats.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(map), $"The terrain has {_splats.Count} splat map(s), not a map {map}.");
        }

        if (Write(_splats[map], rect, rgba))
        {
            _splatModified[map] = true;
            SplatRevision++;
            Revision++;
        }
    }

    /// <summary>Sets the pixels of <paramref name="rect"/> of the map of holes (one byte each, row by row): 0 is a hole.</summary>
    /// <exception cref="InvalidOperationException">The terrain has no map of holes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is not inside the map.</exception>
    /// <exception cref="ArgumentException">The number of bytes is not <c>Width * Height</c>.</exception>
    public void SetHoles(TerrainRect rect, ReadOnlySpan<byte> values)
    {
        TerrainMap holes = Holes ?? throw new InvalidOperationException("The terrain has no map of holes.");
        if (Write(holes, rect, values))
        {
            _holesModified = true;
            HolesRevision++;
            Revision++;
        }
    }

    private static bool Write(TerrainMap map, TerrainRect rect, ReadOnlySpan<byte> values)
    {
        CheckRect(rect, map.Width, map.Height);
        if (values.Length != rect.Width * rect.Height * map.Channels)
        {
            throw new ArgumentException($"A rectangle of {rect.Width}x{rect.Height} pixels has {rect.Width * rect.Height * map.Channels} bytes, not {values.Length}.", nameof(values));
        }

        if (rect.IsEmpty)
        {
            return false;
        }

        int rowBytes = rect.Width * map.Channels;
        for (int row = 0; row < rect.Height; row++)
        {
            values.Slice(row * rowBytes, rowBytes).CopyTo(map.Pixels.AsSpan((((rect.Z + row) * map.Width) + rect.X) * map.Channels, rowBytes));
        }

        return true;
    }

    /// <summary>Whether the ground at (<paramref name="x"/>, <paramref name="z"/>) is a hole: the map of holes is 0 at the pixel that holds the point. A terrain with no map has none.</summary>
    public bool IsHole(float x, float z)
    {
        if (Holes is not { } holes)
        {
            return false;
        }

        int px = Math.Clamp((int)Math.Floor(Math.Clamp(float.IsNaN(x) ? 0f : x, 0f, Size) / Size * holes.Width), 0, holes.Width - 1);
        int pz = Math.Clamp((int)Math.Floor(Math.Clamp(float.IsNaN(z) ? 0f : z, 0f, Size) / Size * holes.Height), 0, holes.Height - 1);
        return holes.Pixels[(pz * holes.Width) + px] == 0;
    }

    /// <summary>
    /// Whether the height sample (<paramref name="x"/>, <paramref name="z"/>) is a hole for the physics, which cuts its height field a sample at a time: the map of holes is 0 where the sample is. A triangle that has a hole
    /// for a corner does not exist (see <see cref="Raycast"/>), so a hole is at least the quads around such a sample.
    /// </summary>
    public bool IsHoleSample(int x, int z) => Holes is not null && IsHole(x * CellSize, z * CellSize);

    /// <summary>
    /// The weights of the layers at (<paramref name="x"/>, <paramref name="z"/>): the splat maps sampled bilinearly (a map of any size is stretched over the terrain), the weights of layers the terrain does not have taken away,
    /// and what is left divided by its sum, so that they add up to 1. Where nothing is left (or the terrain has no splat map) layer 0 has the whole weight.
    /// </summary>
    /// <param name="x">Metres from the -x edge.</param>
    /// <param name="z">Metres from the -z edge.</param>
    /// <param name="weights">At least 8 places: the weight of each layer, 0 to 7.</param>
    /// <exception cref="ArgumentException"><paramref name="weights"/> has fewer than 8 places.</exception>
    public void Weights(float x, float z, Span<float> weights)
    {
        if (weights.Length < TerrainAsset.MaxLayers)
        {
            throw new ArgumentException($"The weights of {TerrainAsset.MaxLayers} layers need {TerrainAsset.MaxLayers} places, not {weights.Length}.", nameof(weights));
        }

        weights[..TerrainAsset.MaxLayers].Clear();
        for (int map = 0; map < _splats.Count; map++)
        {
            SampleSplat(_splats[map], x, z, weights.Slice(map * 4, 4));
        }

        int layers = Math.Max(LayerCount, 1);
        float sum = 0f;
        for (int i = 0; i < TerrainAsset.MaxLayers; i++)
        {
            if (i >= layers)
            {
                weights[i] = 0f;
            }

            sum += weights[i];
        }

        if (sum <= 1e-6f)
        {
            weights[..TerrainAsset.MaxLayers].Clear();
            weights[0] = 1f;
            return;
        }

        for (int i = 0; i < TerrainAsset.MaxLayers; i++)
        {
            weights[i] /= sum;
        }
    }

    /// <summary>The weights of the layers at the point as <see cref="Weights(float, float, Span{float})"/> gives them, in a new array of 8.</summary>
    public float[] Weights(float x, float z)
    {
        float[] weights = new float[TerrainAsset.MaxLayers];
        Weights(x, z, weights);
        return weights;
    }

    /// <summary>The layer with the greatest weight at the point (the lowest number when two tie) and its weight: what a footstep or an impact asks the ground it is on.</summary>
    /// <param name="x">Metres from the -x edge.</param>
    /// <param name="z">Metres from the -z edge.</param>
    public (int Layer, float Weight) LayerAt(float x, float z)
    {
        Span<float> weights = stackalloc float[TerrainAsset.MaxLayers];
        Weights(x, z, weights);
        int best = 0;
        for (int i = 1; i < weights.Length; i++)
        {
            if (weights[i] > weights[best])
            {
                best = i;
            }
        }

        return (best, weights[best]);
    }

    // Bilinear weights of a splat map at the point: pixel centres are half a pixel in, and the edge pixels go on past the edge.
    private void SampleSplat(TerrainMap map, float x, float z, Span<float> into)
    {
        float u = (Math.Clamp(float.IsNaN(x) ? 0f : x, 0f, Size) / Size * map.Width) - 0.5f;
        float v = (Math.Clamp(float.IsNaN(z) ? 0f : z, 0f, Size) / Size * map.Height) - 0.5f;
        int x0 = (int)Math.Floor(u);
        int z0 = (int)Math.Floor(v);
        float fx = u - x0;
        float fz = v - z0;
        int x1 = Math.Clamp(x0 + 1, 0, map.Width - 1);
        int z1 = Math.Clamp(z0 + 1, 0, map.Height - 1);
        x0 = Math.Clamp(x0, 0, map.Width - 1);
        z0 = Math.Clamp(z0, 0, map.Height - 1);
        for (int c = 0; c < 4; c++)
        {
            float p00 = map.Pixels[(((z0 * map.Width) + x0) * 4) + c];
            float p10 = map.Pixels[(((z0 * map.Width) + x1) * 4) + c];
            float p01 = map.Pixels[(((z1 * map.Width) + x0) * 4) + c];
            float p11 = map.Pixels[(((z1 * map.Width) + x1) * 4) + c];
            into[c] = Lerp(Lerp(p00, p10, fx), Lerp(p01, p11, fx), fz) / 255f;
        }
    }

    // ---- The tree ---------------------------------------------------------------------------------------------------------------------

    /// <summary>How many leaf patches lie along a side: <c>(Samples - 1) / LeafQuads</c>, 4 to 256.</summary>
    public int LeavesAcross { get; }

    /// <summary>How many levels the tree has: level 0 is the leaves, the last level is one node for the whole terrain.</summary>
    public int LevelCount { get; }

    /// <summary>How many nodes lie along a side of <paramref name="level"/>.</summary>
    public int NodesAcross(int level)
    {
        CheckLevel(level);
        return LeavesAcross >> level;
    }

    /// <summary>The length of a side of a node of <paramref name="level"/> in metres.</summary>
    public float NodeSize(int level)
    {
        CheckLevel(level);
        return LeafQuads * CellSize * (1 << level);
    }

    /// <summary>The lowest and highest 16-bit height under the node (<paramref name="x"/>, <paramref name="z"/>) of <paramref name="level"/>.</summary>
    public (ushort Min, ushort Max) NodeRaw(int level, int x, int z)
    {
        int index = NodeIndex(level, x, z);
        return (_min[level][index], _max[level][index]);
    }

    /// <summary>The box of a node in the terrain's space: metres from the -x/-z corner, and its lowest and highest height in metres.</summary>
    public void NodeBounds(int level, int x, int z, out Vector3 min, out Vector3 max)
    {
        int index = NodeIndex(level, x, z);
        float size = NodeSize(level);
        min = new Vector3(x * size, ToMetres(_min[level][index]), z * size);
        max = new Vector3((x + 1) * size, ToMetres(_max[level][index]), (z + 1) * size);
    }

    private void CheckLevel(int level) => ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)level, (uint)LevelCount);

    private int NodeIndex(int level, int x, int z)
    {
        CheckLevel(level);
        int across = LeavesAcross >> level;
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)x, (uint)across);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)z, (uint)across);
        return (z * across) + x;
    }

    private void RecomputeLeaf(int leafX, int leafZ)
    {
        int x0 = leafX * LeafQuads;
        int z0 = leafZ * LeafQuads;
        ushort min = ushort.MaxValue;
        ushort max = 0;
        for (int z = z0; z <= z0 + LeafQuads; z++)
        {
            ReadOnlySpan<ushort> row = _heights.AsSpan((z * Samples) + x0, LeafQuads + 1);
            foreach (ushort value in row)
            {
                if (value < min)
                {
                    min = value;
                }

                if (value > max)
                {
                    max = value;
                }
            }
        }

        _min[0][(leafZ * LeavesAcross) + leafX] = min;
        _max[0][(leafZ * LeavesAcross) + leafX] = max;
    }

    private void RecomputeParent(int level, int x, int z)
    {
        int below = LeavesAcross >> (level - 1);
        ushort min = ushort.MaxValue;
        ushort max = 0;
        for (int dz = 0; dz < 2; dz++)
        {
            for (int dx = 0; dx < 2; dx++)
            {
                int child = (((z * 2) + dz) * below) + (x * 2) + dx;
                min = Math.Min(min, _min[level - 1][child]);
                max = Math.Max(max, _max[level - 1][child]);
            }
        }

        int across = LeavesAcross >> level;
        _min[level][(z * across) + x] = min;
        _max[level][(z * across) + x] = max;
    }

    // ---- Rays ---------------------------------------------------------------------------------------------------------------------

    private struct RayNode
    {
        public int Level;
        public int X;
        public int Z;
        public float Enter;
    }

    /// <summary>
    /// The first place a ray meets the ground, going down the tree from the whole terrain to the patches the ray crosses (nearest first) and testing the two triangles of each grid cell in them: the triangles are the ones the
    /// physics height field has (split from <c>(i, j)</c> to <c>(i + 1, j + 1)</c>), and a triangle with a hole sample (<see cref="IsHoleSample"/>) for a corner is not there. A ray that starts under the ground and goes up
    /// meets it too. Space is the terrain's: metres from its -x/-z corner.
    /// </summary>
    /// <param name="origin">Where the ray starts.</param>
    /// <param name="direction">Where it goes; any length but 0.</param>
    /// <param name="maxDistance">How far it goes, in metres.</param>
    /// <param name="hit">The nearest hit, or nothing.</param>
    /// <param name="throughHoles">True meets the ground where it has holes too, as if there were none: what a brush that fills holes points at.</param>
    /// <returns>Whether the ray met the ground within <paramref name="maxDistance"/>.</returns>
    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out TerrainHit hit, bool throughHoles = false)
    {
        hit = default;
        float length = direction.Length();
        if (!(length > 1e-12f) || !float.IsFinite(length) || !(maxDistance > 0f) || !float.IsFinite(origin.X + origin.Y + origin.Z))
        {
            return false;
        }

        Vector3 dir = direction / length;
        float best = maxDistance;
        bool found = false;
        Span<RayNode> stack = stackalloc RayNode[4 * 16];
        int top = 0;
        if (RayBox(origin, dir, LevelCount - 1, 0, 0, best, out float rootEnter, out _))
        {
            stack[top++] = new RayNode { Level = LevelCount - 1, X = 0, Z = 0, Enter = rootEnter };
        }

        Span<RayNode> children = stackalloc RayNode[4];
        while (top > 0)
        {
            RayNode node = stack[--top];
            if (node.Enter > best)
            {
                continue;
            }

            if (node.Level == 0)
            {
                if (TestLeaf(origin, dir, node.X, node.Z, node.Enter, !throughHoles && Holes is not null, ref best, ref hit))
                {
                    found = true;
                }

                continue;
            }

            // The children the ray enters before the best hit, the nearest on top of the stack.
            int count = 0;
            int childLevel = node.Level - 1;
            for (int i = 0; i < 4; i++)
            {
                int cx = (node.X * 2) + (i & 1);
                int cz = (node.Z * 2) + (i >> 1);
                if (RayBox(origin, dir, childLevel, cx, cz, best, out float enter, out _))
                {
                    children[count++] = new RayNode { Level = childLevel, X = cx, Z = cz, Enter = enter };
                }
            }

            for (int i = 1; i < count; i++)
            {
                RayNode item = children[i];
                int j = i - 1;
                while (j >= 0 && children[j].Enter < item.Enter)
                {
                    children[j + 1] = children[j];
                    j--;
                }

                children[j + 1] = item;
            }

            for (int i = 0; i < count; i++)
            {
                stack[top++] = children[i];
            }
        }

        return found;
    }

    // Whether the ray crosses the box of a node before `limit`, and where it enters and leaves it.
    private bool RayBox(Vector3 origin, Vector3 dir, int level, int x, int z, float limit, out float enter, out float exit)
    {
        NodeBounds(level, x, z, out Vector3 min, out Vector3 max);
        enter = 0f;
        exit = limit;
        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
            float d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
            float lo = axis == 0 ? min.X : axis == 1 ? min.Y : min.Z;
            float hi = axis == 0 ? max.X : axis == 1 ? max.Y : max.Z;
            if (Math.Abs(d) < 1e-20f)
            {
                if (o < lo || o > hi)
                {
                    return false;
                }

                continue;
            }

            float t0 = (lo - o) / d;
            float t1 = (hi - o) / d;
            if (t0 > t1)
            {
                (t0, t1) = (t1, t0);
            }

            enter = Math.Max(enter, t0);
            exit = Math.Min(exit, t1);
            if (enter > exit)
            {
                return false;
            }
        }

        return true;
    }

    private bool TestLeaf(Vector3 origin, Vector3 dir, int leafX, int leafZ, float enter, bool holes, ref float best, ref TerrainHit hit)
    {
        // The cells that the part of the ray inside the leaf's box passes over.
        RayBox(origin, dir, 0, leafX, leafZ, best, out float tIn, out float tOut);
        tIn = Math.Max(tIn, enter);
        Vector3 a = origin + (dir * tIn);
        Vector3 b = origin + (dir * tOut);
        int firstX = leafX * LeafQuads;
        int firstZ = leafZ * LeafQuads;
        int cx0 = Math.Clamp((int)Math.Floor(Math.Min(a.X, b.X) / CellSize), firstX, firstX + LeafQuads - 1);
        int cx1 = Math.Clamp((int)Math.Floor(Math.Max(a.X, b.X) / CellSize), firstX, firstX + LeafQuads - 1);
        int cz0 = Math.Clamp((int)Math.Floor(Math.Min(a.Z, b.Z) / CellSize), firstZ, firstZ + LeafQuads - 1);
        int cz1 = Math.Clamp((int)Math.Floor(Math.Max(a.Z, b.Z) / CellSize), firstZ, firstZ + LeafQuads - 1);
        bool found = false;
        for (int cz = cz0; cz <= cz1; cz++)
        {
            for (int cx = cx0; cx <= cx1; cx++)
            {
                if (TestCell(origin, dir, cx, cz, holes, ref best, ref hit))
                {
                    found = true;
                }
            }
        }

        return found;
    }

    // The two triangles of a cell: (x,z) (x,z+1) (x+1,z+1) and (x,z) (x+1,z+1) (x+1,z), each there unless a corner is a hole.
    private bool TestCell(Vector3 origin, Vector3 dir, int cx, int cz, bool holes, ref float best, ref TerrainHit hit)
    {
        if (holes && (IsHoleSample(cx, cz) || IsHoleSample(cx + 1, cz + 1)))
        {
            return false;
        }

        Vector3 v00 = Vertex(cx, cz);
        Vector3 v01 = Vertex(cx, cz + 1);
        Vector3 v10 = Vertex(cx + 1, cz);
        Vector3 v11 = Vertex(cx + 1, cz + 1);
        bool found = false;
        if ((!holes || !IsHoleSample(cx, cz + 1)) && RayTriangle(origin, dir, v00, v01, v11, best, out float t0))
        {
            best = t0;
            hit = MakeHit(origin, dir, t0, v00, v01, v11, cx, cz);
            found = true;
        }

        if ((!holes || !IsHoleSample(cx + 1, cz)) && RayTriangle(origin, dir, v00, v11, v10, best, out float t1))
        {
            best = t1;
            hit = MakeHit(origin, dir, t1, v00, v11, v10, cx, cz);
            found = true;
        }

        return found;
    }

    private Vector3 Vertex(int x, int z) => new(x * CellSize, ToMetres(_heights[(z * Samples) + x]), z * CellSize);

    private static TerrainHit MakeHit(Vector3 origin, Vector3 dir, float t, Vector3 a, Vector3 b, Vector3 c, int cx, int cz)
    {
        Vector3 normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        if (normal.Y < 0f)
        {
            normal = -normal;
        }

        return new TerrainHit(t, origin + (dir * t), normal, cx, cz);
    }

    // Moller-Trumbore; no culling, so the ground is hit from below too. Only a hit nearer than `limit` counts.
    private static bool RayTriangle(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, Vector3 c, float limit, out float t)
    {
        t = 0f;
        Vector3 edge1 = b - a;
        Vector3 edge2 = c - a;
        Vector3 p = Vector3.Cross(dir, edge2);
        float determinant = Vector3.Dot(edge1, p);
        if (Math.Abs(determinant) < 1e-12f)
        {
            return false;
        }

        float inverse = 1f / determinant;
        Vector3 to = origin - a;
        float u = Vector3.Dot(to, p) * inverse;
        if (u < 0f || u > 1f)
        {
            return false;
        }

        Vector3 q = Vector3.Cross(to, edge1);
        float v = Vector3.Dot(dir, q) * inverse;
        if (v < 0f || u + v > 1f)
        {
            return false;
        }

        float distance = Vector3.Dot(edge2, q) * inverse;
        if (distance < 0f || distance > limit)
        {
            return false;
        }

        t = distance;
        return true;
    }
}
