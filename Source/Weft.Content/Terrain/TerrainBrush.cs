using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Weft.Content.Terrain;

/// <summary>What a <see cref="TerrainBrush"/> does to the ground it passes over.</summary>
public enum TerrainBrushMode
{
    /// <summary>Raises the heights.</summary>
    Raise,

    /// <summary>Lowers the heights.</summary>
    Lower,

    /// <summary>Moves each height toward the average of its neighbours.</summary>
    Smooth,

    /// <summary>Moves the heights toward the height the stroke began on.</summary>
    Flatten,

    /// <summary>Paints a layer: its weight goes up and the weights of the others go down, so that they still add up to 1.</summary>
    Paint,

    /// <summary>Cuts holes: the ground under the brush is not drawn or collided with.</summary>
    DigHole,

    /// <summary>Fills holes in again.</summary>
    FillHole,
}

/// <summary>
/// The settings of a terrain brush: what it does (<see cref="Mode"/>), how far it reaches (<see cref="Radius"/>), how much it does at its centre (<see cref="Strength"/>) and how softly it fades toward its rim
/// (<see cref="Falloff"/>). A <see cref="TerrainStroke"/> applies it to a ground.
/// </summary>
public sealed class TerrainBrush
{
    /// <summary>The height change of one dab at full strength and weight, as a share of the terrain's height range (1/512: about a quarter of a metre on a range of 128 metres).</summary>
    public const float RaiseShare = 1f / 512f;

    /// <summary>What the brush does.</summary>
    public TerrainBrushMode Mode { get; set; } = TerrainBrushMode.Raise;

    /// <summary>The radius of the brush on the ground, in metres.</summary>
    public float Radius { get; set; } = 8f;

    /// <summary>
    /// How much one dab does at the centre, 0 to 1. For raising and lowering the height changes by <see cref="RaiseShare"/> of the height range times this; for smoothing and flattening, painting it is the share of the
    /// way the ground goes toward the goal (the average, the flat height, the layer at full weight).
    /// </summary>
    public float Strength { get; set; } = 0.5f;

    /// <summary>How soft the edge is, 0 (a disc with a hard edge) to 1 (a smooth bell: the weight is 1 at the centre and falls to 0 at the radius).</summary>
    public float Falloff { get; set; } = 0.5f;

    /// <summary>The layer a paint brush paints, 0 to 7.</summary>
    public int Layer { get; set; }

    /// <summary>The weight of the brush at <paramref name="distance"/> metres from its centre: 1 up to <c>(1 - falloff)</c> of the radius, then a smooth fall (smoothstep) to 0 at the radius, and 0 beyond.</summary>
    /// <param name="distance">Metres from the centre.</param>
    /// <param name="radius">The radius of the brush.</param>
    /// <param name="falloff">0 to 1.</param>
    public static float Weight(float distance, float radius, float falloff)
    {
        if (!(radius > 0f) || distance >= radius)
        {
            return 0f;
        }

        float t = Math.Max(distance, 0f) / radius;
        float inner = 1f - Math.Clamp(falloff, 0f, 1f);
        if (t <= inner)
        {
            return 1f;
        }

        float u = (t - inner) / Math.Max(1f - inner, 1e-6f);
        return 1f - (u * u * (3f - (2f * u)));
    }
}

/// <summary>
/// A stroke of a <see cref="TerrainBrush"/> over a <see cref="TerrainData"/>: each <see cref="Dab"/> changes the ground where the brush is (through <see cref="TerrainData.SetHeights"/>, <see cref="TerrainData.SetSplat"/>
/// or <see cref="TerrainData.SetHoles"/>, so that the tree, the revisions and the dirty rectangle follow), and <see cref="Finish"/> gives what the stroke changed as a <see cref="TerrainEdit"/> that undoes and redoes it.
/// The brush's settings are those at the time of <see cref="TerrainStroke(TerrainData, TerrainBrush)"/>; a flattening stroke flattens to the height under its first dab. A terrain that has no splat map (or no map of holes) gets one
/// the first time a stroke needs it.
/// </summary>
public sealed class TerrainStroke
{
    /// <summary>The pixels a new splat map or map of holes has along a side, as a function of the samples of the terrain: one pixel to a cell, at least 256 and at most 2048.</summary>
    public static int MapSize(int samples) => Math.Clamp(samples - 1, 256, 2048);

    private readonly TerrainData _data;
    private readonly TerrainEditRecorder _recorder;
    private readonly TerrainBrushMode _mode;
    private readonly float _radius;
    private readonly float _strength;
    private readonly float _falloff;
    private readonly int _layer;
    private readonly string _stem;
    private float _flatHeight;
    private bool _flatSet;
    private int _dabs;

    /// <summary>Starts a stroke over <paramref name="data"/> with the settings of <paramref name="brush"/> as they are now.</summary>
    /// <param name="data">The ground.</param>
    /// <param name="brush">The brush.</param>
    public TerrainStroke(TerrainData data, TerrainBrush brush)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(brush);
        _data = data;
        _mode = brush.Mode;
        _radius = Math.Max(brush.Radius, data.CellSize);
        _strength = Math.Clamp(float.IsFinite(brush.Strength) ? brush.Strength : 0f, 0f, 1f);
        _falloff = Math.Clamp(float.IsFinite(brush.Falloff) ? brush.Falloff : 0f, 0f, 1f);
        _layer = Math.Clamp(brush.Layer, 0, TerrainAsset.MaxLayers - 1);
        string heights = data.Asset.HeightsFile;
        _stem = heights.EndsWith(TerrainMaps.HeightsSuffix, StringComparison.OrdinalIgnoreCase)
            ? heights[..^TerrainMaps.HeightsSuffix.Length]
            : Path.GetFileNameWithoutExtension(heights);
        _stem = Path.GetFileName(_stem);
        if (_stem.Length == 0)
        {
            _stem = "terrain";
        }

        _recorder = new TerrainEditRecorder(data, _stem);
    }

    /// <summary>How many dabs changed the ground so far.</summary>
    public int Dabs => _dabs;

    /// <summary>The height (metres) a flattening stroke flattens to, once its first dab has set it.</summary>
    public float? FlatHeight => _flatSet ? _flatHeight : null;

    /// <summary>
    /// Applies the brush once with its centre at (<paramref name="x"/>, <paramref name="z"/>) metres from the terrain's -x/-z corner. Returns whether anything was within reach (a dab off the terrain does nothing).
    /// </summary>
    /// <param name="x">Metres from the -x edge.</param>
    /// <param name="z">Metres from the -z edge.</param>
    /// <param name="scale">How many dabs' worth this one is (a frame's duration over a sixtieth of a second, for a brush that works while the button is held); 1 for a plain dab.</param>
    public bool Dab(float x, float z, float scale = 1f)
    {
        if (!float.IsFinite(x) || !float.IsFinite(z) || !(scale > 0f) || x < -_radius || z < -_radius || x > _data.Size + _radius || z > _data.Size + _radius)
        {
            return false;
        }

        bool changed = _mode switch
        {
            TerrainBrushMode.Raise or TerrainBrushMode.Lower or TerrainBrushMode.Smooth or TerrainBrushMode.Flatten => DabHeights(x, z, scale),
            TerrainBrushMode.Paint => DabPaint(x, z, scale),
            _ => DabHoles(x, z),
        };
        if (changed)
        {
            _dabs++;
        }

        return changed;
    }

    /// <summary>Ends the stroke: what it changed, or null when it changed nothing. The edit applies and undoes the whole stroke.</summary>
    public TerrainEdit? Finish() => _recorder.Finish();

    // ---- Heights ----------------------------------------------------------------------------------------------------------------------

    private bool DabHeights(float x, float z, float scale)
    {
        TerrainData data = _data;
        float cell = data.CellSize;
        int x0 = Math.Max(0, (int)Math.Ceiling((x - _radius) / cell));
        int x1 = Math.Min(data.Samples - 1, (int)Math.Floor((x + _radius) / cell));
        int z0 = Math.Max(0, (int)Math.Ceiling((z - _radius) / cell));
        int z1 = Math.Min(data.Samples - 1, (int)Math.Floor((z + _radius) / cell));
        if (x1 < x0 || z1 < z0)
        {
            return false;
        }

        if (_mode == TerrainBrushMode.Flatten && !_flatSet)
        {
            _flatHeight = data.HeightAt(Math.Clamp(x, 0f, data.Size), Math.Clamp(z, 0f, data.Size));
            _flatSet = true;
        }

        // The border of one sample is read for smoothing: the average of the 3x3 around a sample of the rectangle is taken from what the rectangle was before this dab.
        int bx0 = Math.Max(0, x0 - 1);
        int bz0 = Math.Max(0, z0 - 1);
        int bx1 = Math.Min(data.Samples - 1, x1 + 1);
        int bz1 = Math.Min(data.Samples - 1, z1 + 1);
        var border = new TerrainRect(bx0, bz0, bx1 - bx0 + 1, bz1 - bz0 + 1);
        var before = new ushort[border.Width * border.Height];
        data.GetHeights(border, before);

        var rect = new TerrainRect(x0, z0, x1 - x0 + 1, z1 - z0 + 1);
        var values = new ushort[rect.Width * rect.Height];
        float raise = _strength * TerrainBrush.RaiseShare * ushort.MaxValue * scale; // in raw units: a share of the range, whatever the range is in metres
        float flat = data.ToRaw(_flatHeight);
        bool any = false;
        for (int j = 0; j < rect.Height; j++)
        {
            for (int i = 0; i < rect.Width; i++)
            {
                int sx = x0 + i;
                int sz = z0 + j;
                ushort old = before[((sz - bz0) * border.Width) + (sx - bx0)];
                float dx = (sx * cell) - x;
                float dz = (sz * cell) - z;
                float w = TerrainBrush.Weight(MathF.Sqrt((dx * dx) + (dz * dz)), _radius, _falloff);
                float result = old;
                if (w > 0f)
                {
                    switch (_mode)
                    {
                        case TerrainBrushMode.Raise:
                            result = old + (raise * w);
                            break;
                        case TerrainBrushMode.Lower:
                            result = old - (raise * w);
                            break;
                        case TerrainBrushMode.Smooth:
                            {
                                float sum = 0f;
                                int count = 0;
                                for (int nz = Math.Max(sz - 1, bz0); nz <= Math.Min(sz + 1, bz1); nz++)
                                {
                                    for (int nx = Math.Max(sx - 1, bx0); nx <= Math.Min(sx + 1, bx1); nx++)
                                    {
                                        sum += before[((nz - bz0) * border.Width) + (nx - bx0)];
                                        count++;
                                    }
                                }

                                result = old + (((sum / count) - old) * Math.Min(1f, _strength * w * scale));
                                break;
                            }

                        case TerrainBrushMode.Flatten:
                            result = old + ((flat - old) * Math.Min(1f, _strength * w * scale));
                            break;
                    }
                }

                ushort next = (ushort)Math.Clamp((int)MathF.Round(result), 0, ushort.MaxValue);
                values[(j * rect.Width) + i] = next;
                any |= next != old;
            }
        }

        if (!any)
        {
            return false;
        }

        _recorder.CaptureHeights(rect);
        data.SetHeights(rect, values);
        return true;
    }

    // ---- Splat maps -------------------------------------------------------------------------------------------------------------------

    private bool DabPaint(float x, float z, float scale)
    {
        TerrainData data = _data;
        int layers = Math.Max(data.LayerCount, 1);
        int layer = Math.Min(_layer, layers - 1);
        int needed = (layer / 4) + 1;
        if (data.Splats.Count < needed)
        {
            data.EnsureSplatMap(needed - 1, MapSize(data.Samples), _stem);
        }

        TerrainMap first = data.Splats[0];
        if (!PixelRange(first, x, z, out int x0, out int z0, out int x1, out int z1))
        {
            return false;
        }

        // Both maps share their size when the terrain made them; maps of another size (made by hand) are painted separately by the same rule, each at its own pixels.
        bool any = false;
        Span<float> weights = stackalloc float[TerrainAsset.MaxLayers];
        for (int j = z0; j <= z1; j++)
        {
            for (int i = x0; i <= x1; i++)
            {
                float px = (i + 0.5f) / first.Width * data.Size;
                float pz = (j + 0.5f) / first.Height * data.Size;
                float w = TerrainBrush.Weight(MathF.Sqrt(((px - x) * (px - x)) + ((pz - z) * (pz - z))), _radius, _falloff);
                if (w <= 0f)
                {
                    continue;
                }

                float a = Math.Min(1f, _strength * w * scale);
                if (a <= 0f)
                {
                    continue;
                }

                any |= PaintPixel(i, j, first, layer, a, weights);
            }
        }

        return any;
    }

    private bool PaintPixel(int i, int j, TerrainMap first, int layer, float a, Span<float> weights)
    {
        TerrainData data = _data;
        int count = Math.Min(data.Splats.Count, 2);
        weights.Clear();
        float sum = 0f;
        Span<byte> before = stackalloc byte[TerrainAsset.MaxLayers];
        for (int map = 0; map < count; map++)
        {
            TerrainMap m = data.Splats[map];
            int mi = map == 0 ? i : Math.Min(m.Width - 1, i * m.Width / first.Width);
            int mj = map == 0 ? j : Math.Min(m.Height - 1, j * m.Height / first.Height);
            for (int c = 0; c < 4; c++)
            {
                byte b = m.Pixels[((((mj * m.Width) + mi) * 4) + c)];
                before[(map * 4) + c] = b;
                weights[(map * 4) + c] = (map * 4) + c < Math.Max(data.LayerCount, 1) ? b / 255f : 0f;
                sum += weights[(map * 4) + c];
            }
        }

        if (sum <= 1e-6f)
        {
            weights.Clear();
            weights[0] = 1f;
            sum = 1f;
        }

        Span<byte> after = stackalloc byte[TerrainAsset.MaxLayers];
        int total = 0;
        int largest = 0;
        for (int c = 0; c < TerrainAsset.MaxLayers; c++)
        {
            float w = (weights[c] / sum) * (1f - a);
            if (c == layer)
            {
                w += a;
            }

            after[c] = (byte)Math.Clamp((int)MathF.Round(w * 255f), 0, 255);
            total += after[c];
            if (after[c] > after[largest])
            {
                largest = c;
            }
        }

        // The weights add up to 255 whatever the rounding did: the largest takes the difference.
        after[largest] = (byte)Math.Clamp(after[largest] + (255 - total), 0, 255);
        bool changed = false;
        for (int c = 0; c < count * 4; c++)
        {
            changed |= after[c] != before[c];
        }

        if (!changed)
        {
            return false;
        }

        for (int map = 0; map < count; map++)
        {
            TerrainMap m = data.Splats[map];
            int mi = map == 0 ? i : Math.Min(m.Width - 1, i * m.Width / first.Width);
            int mj = map == 0 ? j : Math.Min(m.Height - 1, j * m.Height / first.Height);
            var rect = new TerrainRect(mi, mj, 1, 1);
            _recorder.CaptureSplat(map, rect);
            data.SetSplat(map, rect, after.Slice(map * 4, 4));
        }

        return true;
    }

    // ---- Holes ------------------------------------------------------------------------------------------------------------------------

    private bool DabHoles(float x, float z)
    {
        TerrainData data = _data;
        bool dig = _mode == TerrainBrushMode.DigHole;
        if (data.Holes is null)
        {
            if (!dig)
            {
                return false; // nothing to fill
            }

            data.EnsureHolesMap(MapSize(data.Samples), _stem);
        }

        TerrainMap holes = data.Holes!;
        if (!PixelRange(holes, x, z, out int x0, out int z0, out int x1, out int z1))
        {
            return false;
        }

        var rect = new TerrainRect(x0, z0, x1 - x0 + 1, z1 - z0 + 1);
        var values = new byte[rect.Width * rect.Height];
        bool any = false;
        for (int j = 0; j < rect.Height; j++)
        {
            for (int i = 0; i < rect.Width; i++)
            {
                byte old = holes.Pixels[((z0 + j) * holes.Width) + x0 + i];
                float px = ((x0 + i) + 0.5f) / holes.Width * data.Size;
                float pz = ((z0 + j) + 0.5f) / holes.Height * data.Size;
                float w = TerrainBrush.Weight(MathF.Sqrt(((px - x) * (px - x)) + ((pz - z) * (pz - z))), _radius, _falloff);
                byte next = w >= 0.5f ? (dig ? (byte)0 : (byte)255) : old;
                values[(j * rect.Width) + i] = next;
                any |= next != old;
            }
        }

        if (!any)
        {
            return false;
        }

        _recorder.CaptureHoles(rect);
        data.SetHoles(rect, values);
        return true;
    }

    // The pixels of a map whose centres the brush may reach.
    private bool PixelRange(TerrainMap map, float x, float z, out int x0, out int z0, out int x1, out int z1)
    {
        float scaleX = map.Width / _data.Size;
        float scaleZ = map.Height / _data.Size;
        x0 = Math.Max(0, (int)Math.Floor(((x - _radius) * scaleX) - 0.5f));
        x1 = Math.Min(map.Width - 1, (int)Math.Ceiling(((x + _radius) * scaleX) - 0.5f));
        z0 = Math.Max(0, (int)Math.Floor(((z - _radius) * scaleZ) - 0.5f));
        z1 = Math.Min(map.Height - 1, (int)Math.Ceiling(((z + _radius) * scaleZ) - 0.5f));
        return x1 >= x0 && z1 >= z0;
    }
}

/// <summary>
/// What a stroke (or another edit of a ground's maps) changed, as the tiles of the maps it touched before and after: <see cref="Undo"/> puts the ground back as it was and <see cref="Apply"/> does the edit again. Tiles that
/// came out as they went in are not kept, and a tile whose bytes are over a few kilobytes is stored deflated. Applying goes through <see cref="TerrainData"/>'s setters, so the tree, the revisions (and so the GPU copies) follow.
/// </summary>
public sealed class TerrainEdit
{
    private readonly List<TerrainEditTile> _tiles;
    private readonly string _stem;

    internal TerrainEdit(List<TerrainEditTile> tiles, string stem)
    {
        _tiles = tiles;
        _stem = stem;
    }

    /// <summary>
    /// Sets every height of <paramref name="data"/> to <paramref name="heights"/> (<c>Samples * Samples</c> of them, row by row: an imported heightmap) and returns the edit that undoes it; null when they were the same.
    /// </summary>
    /// <param name="data">The ground.</param>
    /// <param name="heights">The new heights.</param>
    /// <param name="stem">The name of the document's file without its extension (for maps an undo has to make again).</param>
    public static TerrainEdit? ReplaceHeights(TerrainData data, ReadOnlySpan<ushort> heights, string stem = "terrain")
    {
        ArgumentNullException.ThrowIfNull(data);
        var recorder = new TerrainEditRecorder(data, stem);
        var all = new TerrainRect(0, 0, data.Samples, data.Samples);
        recorder.CaptureHeights(all);
        data.SetHeights(all, heights);
        return recorder.Finish();
    }

    /// <summary>Whether the edit changed nothing.</summary>
    public bool IsEmpty => _tiles.Count == 0;

    /// <summary>How many tiles of maps the edit holds.</summary>
    public int TileCount => _tiles.Count;

    /// <summary>The memory the edit holds, in bytes (what it keeps of the maps before and after, deflated where that is smaller).</summary>
    public long ByteSize
    {
        get
        {
            long size = 0;
            foreach (TerrainEditTile tile in _tiles)
            {
                size += tile.Before.Length + tile.After.Length;
            }

            return size;
        }
    }

    /// <summary>The rectangle of heights the edit changed (empty when it changed none).</summary>
    public TerrainRect HeightsRect
    {
        get
        {
            TerrainRect union = TerrainRect.Empty;
            foreach (TerrainEditTile tile in _tiles)
            {
                if (tile.Map == TerrainEditTile.HeightsMap)
                {
                    union = TerrainRect.Union(union, tile.Rect);
                }
            }

            return union;
        }
    }

    /// <summary>Whether the edit changed a splat map or the map of holes.</summary>
    public bool ChangesMaps
    {
        get
        {
            foreach (TerrainEditTile tile in _tiles)
            {
                if (tile.Map != TerrainEditTile.HeightsMap)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Does the edit (again): every tile is set to what it was after the stroke.</summary>
    /// <param name="data">The ground the edit was made on.</param>
    public void Apply(TerrainData data) => Write(data, after: true);

    /// <summary>Takes the edit back: every tile is set to what it was before the stroke.</summary>
    /// <param name="data">The ground the edit was made on.</param>
    public void Undo(TerrainData data) => Write(data, after: false);

    private void Write(TerrainData data, bool after)
    {
        ArgumentNullException.ThrowIfNull(data);
        string stem = _stem;
        foreach (TerrainEditTile tile in _tiles)
        {
            byte[] bytes = tile.Unpack(after ? tile.After : tile.Before);
            switch (tile.Map)
            {
                case TerrainEditTile.HeightsMap:
                    data.SetHeights(tile.Rect, MemoryMarshal.Cast<byte, ushort>(bytes));
                    break;
                case TerrainEditTile.HolesMap:
                    if (data.Holes is null)
                    {
                        data.EnsureHolesMap(tile.MapSize, stem);
                    }

                    data.SetHoles(tile.Rect, bytes);
                    break;
                default:
                    if (data.Splats.Count <= tile.Map)
                    {
                        data.EnsureSplatMap(tile.Map, tile.MapSize, stem);
                    }

                    data.SetSplat(tile.Map, tile.Rect, bytes);
                    break;
            }
        }
    }
}

/// <summary>One tile of one map in a <see cref="TerrainEdit"/>: its rectangle and its bytes before and after, possibly deflated.</summary>
internal sealed class TerrainEditTile(int map, TerrainRect rect, int mapSize, byte[] before, byte[] after, int rawLength)
{
    public const int HeightsMap = -1;
    public const int HolesMap = 2;

    /// <summary>-1 the heights, 0 and 1 the splat maps, 2 the holes.</summary>
    public int Map { get; } = map;

    public TerrainRect Rect { get; } = rect;

    /// <summary>The width of the map the tile is in (a map the edit has to make again is square).</summary>
    public int MapSize { get; } = mapSize;

    public byte[] Before { get; } = before;

    public byte[] After { get; } = after;

    private readonly int _rawLength = rawLength;

    public byte[] Unpack(byte[] stored)
    {
        if (stored.Length == _rawLength)
        {
            return stored;
        }

        var raw = new byte[_rawLength];
        using var input = new MemoryStream(stored);
        using var inflate = new DeflateStream(input, CompressionMode.Decompress);
        inflate.ReadExactly(raw);
        return raw;
    }

    // Deflated when that is smaller (a deflated copy that is exactly the raw length would be taken for a raw one: it is kept raw then).
    public static byte[] Pack(byte[] raw)
    {
        if (raw.Length < 4096)
        {
            return raw;
        }

        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            deflate.Write(raw);
        }

        return output.Length < raw.Length ? output.ToArray() : raw;
    }
}

/// <summary>Remembers what the tiles of a ground's maps were before a stroke touched them, and builds the <see cref="TerrainEdit"/> once the stroke is over.</summary>
internal sealed class TerrainEditRecorder(TerrainData data, string stem)
{
    /// <summary>The samples (or pixels) along a side of a tile.</summary>
    public const int TileSize = 64;

    private readonly Dictionary<(int Map, int X, int Z), byte[]> _before = [];

    public void CaptureHeights(TerrainRect rect) => Capture(TerrainEditTile.HeightsMap, rect, data.Samples, data.Samples);

    public void CaptureSplat(int map, TerrainRect rect) => Capture(map, rect, data.Splats[map].Width, data.Splats[map].Height);

    public void CaptureHoles(TerrainRect rect) => Capture(TerrainEditTile.HolesMap, rect, data.Holes!.Width, data.Holes.Height);

    private void Capture(int map, TerrainRect rect, int width, int height)
    {
        for (int tz = rect.Z / TileSize; tz <= (rect.Bottom - 1) / TileSize; tz++)
        {
            for (int tx = rect.X / TileSize; tx <= (rect.Right - 1) / TileSize; tx++)
            {
                if (!_before.ContainsKey((map, tx, tz)))
                {
                    _before[(map, tx, tz)] = Read(map, TileRect(tx, tz, width, height));
                }
            }
        }
    }

    private static TerrainRect TileRect(int tx, int tz, int width, int height) =>
        new(tx * TileSize, tz * TileSize, Math.Min(TileSize, width - (tx * TileSize)), Math.Min(TileSize, height - (tz * TileSize)));

    private byte[] Read(int map, TerrainRect rect)
    {
        switch (map)
        {
            case TerrainEditTile.HeightsMap:
                {
                    var values = new ushort[rect.Width * rect.Height];
                    data.GetHeights(rect, values);
                    return MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
                }

            default:
                {
                    TerrainMap m = map == TerrainEditTile.HolesMap ? data.Holes! : data.Splats[map];
                    int channels = m.Channels;
                    var bytes = new byte[rect.Width * rect.Height * channels];
                    for (int row = 0; row < rect.Height; row++)
                    {
                        m.Pixels.AsSpan((((rect.Z + row) * m.Width) + rect.X) * channels, rect.Width * channels).CopyTo(bytes.AsSpan(row * rect.Width * channels));
                    }

                    return bytes;
                }
        }
    }

    public TerrainEdit? Finish()
    {
        var tiles = new List<TerrainEditTile>();
        foreach (((int map, int tx, int tz), byte[] before) in _before)
        {
            int width = map == TerrainEditTile.HeightsMap ? data.Samples : map == TerrainEditTile.HolesMap ? data.Holes!.Width : data.Splats[map].Width;
            int height = map == TerrainEditTile.HeightsMap ? data.Samples : map == TerrainEditTile.HolesMap ? data.Holes!.Height : data.Splats[map].Height;
            TerrainRect rect = TileRect(tx, tz, width, height);
            byte[] after = Read(map, rect);
            if (after.AsSpan().SequenceEqual(before))
            {
                continue;
            }

            tiles.Add(new TerrainEditTile(map, rect, width, TerrainEditTile.Pack(before), TerrainEditTile.Pack(after), after.Length));
        }

        _before.Clear();
        if (tiles.Count == 0)
        {
            return null;
        }

        tiles.Sort(static (a, b) => a.Map != b.Map ? a.Map.CompareTo(b.Map) : a.Rect.Z != b.Rect.Z ? a.Rect.Z.CompareTo(b.Rect.Z) : a.Rect.X.CompareTo(b.Rect.X));
        return new TerrainEdit(tiles, stem);
    }
}
