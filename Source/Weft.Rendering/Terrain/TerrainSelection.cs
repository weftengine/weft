using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Numerics;

namespace Weft.Rendering;

/// <summary>
/// How a node of the terrain's quadtree borders its neighbours, side by side: the nibble of <see cref="Coarser"/> says which sides have a neighbour one level coarser (the node's vertices on that side that the coarser
/// grid does not have are fully morphed onto the coarser edge), the nibble of <see cref="Finer"/> which have one a level finer (the node's vertices on that side do not morph at all, so that the finer neighbour's vertices
/// that coincide with them are where they are). A side is -x, +x, -z, +z: bits 0 to 3 of a nibble. Neighbours of the same level (and the terrain's own border) have none.
/// </summary>
[Flags]
public enum TerrainEdges : byte
{
    /// <summary>No neighbour of another level.</summary>
    None = 0,

    /// <summary>The -x side has a coarser neighbour.</summary>
    CoarserMinX = 1,

    /// <summary>The +x side has a coarser neighbour.</summary>
    CoarserMaxX = 2,

    /// <summary>The -z side has a coarser neighbour.</summary>
    CoarserMinZ = 4,

    /// <summary>The +z side has a coarser neighbour.</summary>
    CoarserMaxZ = 8,

    /// <summary>The -x side has a finer neighbour.</summary>
    FinerMinX = 16,

    /// <summary>The +x side has a finer neighbour.</summary>
    FinerMaxX = 32,

    /// <summary>The -z side has a finer neighbour.</summary>
    FinerMinZ = 64,

    /// <summary>The +z side has a finer neighbour.</summary>
    FinerMaxZ = 128,
}

/// <summary>One patch of the terrain that a view draws: the node (<paramref name="Level"/> 0 is the finest, a patch of <see cref="TerrainData.LeafQuads"/> quads that are one cell wide; each level up doubles the quads' width) at column <paramref name="X"/> and row <paramref name="Z"/> of its level, and how it borders its neighbours.</summary>
public readonly record struct TerrainNode(int Level, int X, int Z, TerrainEdges Edges);

/// <summary>The volume a view sees, as the selection culls nodes against it (in the camera-relative space the renderer works in).</summary>
public readonly struct TerrainCull
{
    private readonly byte _kind;
    private readonly Frustum _frustum;
    private readonly CascadeData _cascade;

    private readonly Vector3 _sphere;
    private readonly float _radius;

    private TerrainCull(Vector3 center, float radius)
    {
        _kind = 3;
        _sphere = center;
        _radius = radius;
    }

    private TerrainCull(byte kind, Frustum frustum, CascadeData cascade)
    {
        _kind = kind;
        _frustum = frustum;
        _cascade = cascade;
    }

    /// <summary>No culling: every node counts.</summary>
    public static TerrainCull None => default;

    /// <summary>The camera's view volume.</summary>
    public static TerrainCull ForFrustum(in Frustum frustum) => new(1, frustum, default);

    /// <summary>A sun cascade's orthographic volume (which reaches back toward the sun, to what is not in the camera's view and casts into it).</summary>
    public static TerrainCull ForCascade(in CascadeData cascade) => new(2, default, cascade);

    /// <summary>The reach of a point or spot light: a sphere (camera-relative centre).</summary>
    public static TerrainCull ForSphere(Vector3 center, float radius) => new(center, radius);

    /// <summary>Whether a box (<paramref name="center"/> and half sizes <paramref name="extents"/>, relative to the camera) touches the volume.</summary>
    public bool Intersects(Vector3 center, Vector3 extents) => _kind switch
    {
        1 => _frustum.Intersects(center, extents),
        2 => ShadowMath.IntersectsOrtho(center, extents, _cascade),
        3 => Vector3.DistanceSquared(_sphere, Vector3.Clamp(_sphere, center - extents, center + extents)) <= _radius * _radius,
        _ => true,
    };
}

/// <summary>
/// Chooses what a view draws of a terrain (CDLOD: continuous distance-dependent levels of detail over the terrain's quadtree of boxes, <c>Docs/engine/terrain.md</c>). Level <c>L</c> is drawn where the camera is at least
/// <c>range(L - 1)</c> from the node's box and the parent's is within <c>range(L)</c>, a range being <see cref="TerrainSelector.Range"/>: <c>rangeScale</c> node widths of its level, so the distances double with each level.
/// The selection covers the terrain exactly once, is balanced (neighbours differ by one level at most, so that the edges can be made to meet without cracks: <see cref="TerrainEdges"/>), leaves out the nodes outside the
/// view's volume and keeps to a cap on nodes by widening the ranges until it does. Pure CPU, no allocation once it has run for a terrain: one selector is kept for each terrain and view.
/// </summary>
public sealed class TerrainSelector
{
    /// <summary>The nodes the camera's view draws at most, before the selector makes the ranges smaller (<see cref="Capped"/>).</summary>
    public const int DefaultMaxNodes = 2048;

    /// <summary>How many node widths a level reaches by default (<c>rangeScale</c> of <see cref="Select"/>): 5 is what makes the morph of a vertex complete before the node is replaced, whatever the node's shape (see <see cref="MorphRange"/>).</summary>
    public const float DefaultRangeScale = 5f;

    /// <summary>The share of the distance between two ranges over which a level morphs into the next.</summary>
    public const float MorphZone = 0.3f;

    private TerrainData? _data;
    private bool[][] _selected = [];
    private readonly List<int> _touched = [];
    private readonly List<(int Level, int X, int Z)> _list = [];
    private readonly Stack<(int Level, int X, int Z)> _stack = new();
    private readonly Queue<(int Level, int X, int Z)> _queue = new();
    private readonly List<TerrainNode> _nodes = [];

    /// <summary>The nodes the last <see cref="Select"/> chose, finest first within no particular order.</summary>
    public IReadOnlyList<TerrainNode> Nodes => _nodes;

    /// <summary>True when the last <see cref="Select"/> had more nodes than its cap and made the ranges smaller to fit (<see cref="RangeScale"/> is then below what was asked).</summary>
    public bool Capped { get; private set; }

    /// <summary>The range scale the last <see cref="Select"/> chose its nodes by (what was asked, or less when it was capped): the morph ranges of the draw have to be made from this.</summary>
    public float RangeScale { get; private set; }

    /// <summary>
    /// How far the camera has to be from a node of <paramref name="level"/> for its parent to be drawn instead of its children: <paramref name="rangeScale"/> times the width of a node of that level. The distances double with the level.
    /// </summary>
    public static float Range(TerrainData data, int level, float rangeScale)
    {
        ArgumentNullException.ThrowIfNull(data);
        return rangeScale * data.NodeSize(level);
    }

    /// <summary>
    /// The distances between which the vertices of a node of <paramref name="level"/> move onto the next coarser level's grid: from <see cref="MorphZone"/> of the way back from the level's range (<c>Range(level)</c>) toward
    /// the one below it, to the range itself. A node's parent replaces it where the node's box is <c>Range(level)</c> away, and every vertex of the node is at least that far then, so every vertex has finished morphing;
    /// the parent's own vertices have not started while they are within <c>Range(level) + 0.7 * Range(level)</c> (its width diagonal is 2.83 node widths of the child level, a range is at least 5 of them).
    /// </summary>
    public static (float Start, float End) MorphRange(TerrainData data, int level, float rangeScale)
    {
        float end = Range(data, level, rangeScale);
        float before = level == 0 ? 0f : Range(data, level - 1, rangeScale);
        return (end - ((end - before) * MorphZone), end);
    }

    /// <summary>
    /// Chooses the nodes of <paramref name="data"/> to draw. <paramref name="origin"/> is the terrain's -x/-z corner relative to the camera, which is where every distance is measured from and the volume is in.
    /// The node's height range counts: the box of a node is the one of the tree. <paramref name="maxNodes"/> (at least 1) is the most nodes it may return; when the result is larger the ranges are made 20% smaller until it fits
    /// (<see cref="Capped"/>).
    /// </summary>
    /// <returns>The number of nodes.</returns>
    public int Select(TerrainData data, Vector3 origin, in TerrainCull cull, float rangeScale = DefaultRangeScale, int maxNodes = DefaultMaxNodes)
    {
        ArgumentNullException.ThrowIfNull(data);
        maxNodes = Math.Max(1, maxNodes);
        rangeScale = float.IsFinite(rangeScale) && rangeScale > 0f ? rangeScale : DefaultRangeScale;
        Prepare(data);
        Capped = false;
        float scale = rangeScale;
        for (int attempt = 0; ; attempt++)
        {
            Run(data, origin, cull, scale);
            if (_nodes.Count <= maxNodes || attempt >= 24)
            {
                break;
            }

            Capped = true;
            scale *= 0.8f;
        }

        RangeScale = scale;
        if (_nodes.Count > maxNodes)
        {
            _nodes.RemoveRange(maxNodes, _nodes.Count - maxNodes);
        }

        return _nodes.Count;
    }

    private void Prepare(TerrainData data)
    {
        if (!ReferenceEquals(_data, data))
        {
            _data = data;
            _selected = new bool[data.LevelCount][];
            for (int level = 0; level < data.LevelCount; level++)
            {
                int across = data.NodesAcross(level);
                _selected[level] = new bool[across * across];
            }

            _touched.Clear();
        }
    }

    private void Mark(TerrainData data, int level, int x, int z)
    {
        int index = (z * data.NodesAcross(level)) + x;
        _selected[level][index] = true;
        _touched.Add((level << 24) | index);
        _list.Add((level, x, z));
    }

    private bool IsSelected(TerrainData data, int level, int x, int z) => _selected[level][(z * data.NodesAcross(level)) + x];

    private void Run(TerrainData data, Vector3 origin, in TerrainCull cull, float scale)
    {
        foreach (int key in _touched)
        {
            _selected[key >> 24][key & 0xFFFFFF] = false;
        }

        _touched.Clear();
        _list.Clear();
        _nodes.Clear();
        _stack.Clear();
        _stack.Push((data.LevelCount - 1, 0, 0));
        while (_stack.Count > 0)
        {
            (int level, int x, int z) = _stack.Pop();
            float distance = Boxed(data, origin, level, x, z, out Vector3 center, out Vector3 extents);
            if (level > 0 && distance < Range(data, level - 1, scale) && cull.Intersects(center, extents))
            {
                _stack.Push((level - 1, x * 2, z * 2));
                _stack.Push((level - 1, (x * 2) + 1, z * 2));
                _stack.Push((level - 1, x * 2, (z * 2) + 1));
                _stack.Push((level - 1, (x * 2) + 1, (z * 2) + 1));
            }
            else
            {
                Mark(data, level, x, z);
            }
        }

        Balance(data);

        // What is left of the list (the nodes that were split are no longer marked).
        foreach ((int level, int x, int z) in _list)
        {
            if (!IsSelected(data, level, x, z))
            {
                continue;
            }

            Boxed(data, origin, level, x, z, out Vector3 center, out Vector3 extents);
            if (cull.Intersects(center, extents))
            {
                _nodes.Add(new TerrainNode(level, x, z, EdgesOf(data, level, x, z)));
            }
        }
    }

    // The box of a node relative to the camera, and the distance from the camera (the origin) to it.
    private static float Boxed(TerrainData data, Vector3 origin, int level, int x, int z, out Vector3 center, out Vector3 extents)
    {
        data.NodeBounds(level, x, z, out Vector3 min, out Vector3 max);
        extents = (max - min) * 0.5f;
        center = origin + ((min + max) * 0.5f);
        Vector3 delta = Vector3.Max(Vector3.Abs(center) - extents, Vector3.Zero);
        return delta.Length();
    }

    // Splits every node that has a neighbour two levels finer or more, until none has: then a node's neighbours are a level coarser, the same level or a level finer.
    private void Balance(TerrainData data)
    {
        int top = data.LevelCount - 1;
        _queue.Clear();
        foreach ((int, int, int) node in _list)
        {
            _queue.Enqueue(node);
        }

        Span<(int Dx, int Dz)> sides = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        while (_queue.Count > 0)
        {
            (int level, int x, int z) = _queue.Dequeue();
            if (!IsSelected(data, level, x, z))
            {
                continue;
            }

            int across = data.NodesAcross(level);
            bool split = false;
            foreach ((int dx, int dz) in sides)
            {
                int nx = x + dx;
                int nz = z + dz;
                if ((uint)nx >= (uint)across || (uint)nz >= (uint)across)
                {
                    continue;
                }

                for (int l = level + 2; l <= top && !split; l++)
                {
                    int ax = nx >> (l - level);
                    int az = nz >> (l - level);
                    if (!IsSelected(data, l, ax, az))
                    {
                        continue;
                    }

                    // The neighbour's node is two levels coarser or more: split it, and look at this node (and the new ones) again.
                    _selected[l][(az * data.NodesAcross(l)) + ax] = false;
                    for (int c = 0; c < 4; c++)
                    {
                        int cx = (ax * 2) + (c & 1);
                        int cz = (az * 2) + (c >> 1);
                        Mark(data, l - 1, cx, cz);
                        _queue.Enqueue((l - 1, cx, cz));
                    }

                    split = true;
                }

                if (split)
                {
                    break;
                }
            }

            if (split)
            {
                _queue.Enqueue((level, x, z));
            }
        }
    }

    private TerrainEdges EdgesOf(TerrainData data, int level, int x, int z)
    {
        int across = data.NodesAcross(level);
        int top = data.LevelCount - 1;
        var edges = TerrainEdges.None;
        Span<(int Dx, int Dz)> sides = [(-1, 0), (1, 0), (0, -1), (0, 1)];
        for (int side = 0; side < 4; side++)
        {
            int nx = x + sides[side].Dx;
            int nz = z + sides[side].Dz;
            if ((uint)nx >= (uint)across || (uint)nz >= (uint)across || IsSelected(data, level, nx, nz))
            {
                continue;
            }

            if (level < top && IsSelected(data, level + 1, nx >> 1, nz >> 1))
            {
                edges |= (TerrainEdges)(1 << side);
            }
            else
            {
                edges |= (TerrainEdges)(16 << side);
            }
        }

        return edges;
    }
}

/// <summary>The arithmetic of a terrain's vertices that the vertex shader (<c>terrain.slang</c>) does, as the CPU twin the tests compare the geometry with.</summary>
public static class TerrainMath
{
    /// <summary>The quads along a side of a patch: <see cref="TerrainData.LeafQuads"/>.</summary>
    public const int PatchQuads = TerrainData.LeafQuads;

    /// <summary>The vertices along a side of a patch.</summary>
    public const int PatchVertices = PatchQuads + 1;

    /// <summary>The share of the way to the next level's grid a vertex has moved at <paramref name="distance"/> from the camera, 0 to 1.</summary>
    public static float Morph(float distance, float start, float end) => Math.Clamp((distance - start) / MathF.Max(end - start, 1e-6f), 0f, 1f);

    /// <summary>The morph of the vertex (<paramref name="vx"/>, <paramref name="vz"/>) of a patch after its node's borders have their say: 1 on a side whose neighbour is coarser, 0 on a side whose neighbour is finer.</summary>
    public static float EdgeMorph(float morph, int vx, int vz, TerrainEdges edges)
    {
        bool coarser = (vx == 0 && (edges & TerrainEdges.CoarserMinX) != 0) || (vx == PatchQuads && (edges & TerrainEdges.CoarserMaxX) != 0)
            || (vz == 0 && (edges & TerrainEdges.CoarserMinZ) != 0) || (vz == PatchQuads && (edges & TerrainEdges.CoarserMaxZ) != 0);
        if (coarser)
        {
            return 1f;
        }

        bool finer = (vx == 0 && (edges & TerrainEdges.FinerMinX) != 0) || (vx == PatchQuads && (edges & TerrainEdges.FinerMaxX) != 0)
            || (vz == 0 && (edges & TerrainEdges.FinerMinZ) != 0) || (vz == PatchQuads && (edges & TerrainEdges.FinerMaxZ) != 0);
        return finer ? 0f : morph;
    }

    /// <summary>
    /// The place in the terrain's space (x and z in metres from the corner, y the height in metres) of the vertex (<paramref name="vx"/>, <paramref name="vz"/>) of a patch of <paramref name="node"/>, with the vertex
    /// moved <paramref name="morph"/> of the way onto the next coarser grid: a vertex that is odd in x or z (a coarser grid does not have it) goes to the height the coarser grid's triangles have there (the mean of its two neighbours
    /// along the edge, or along the diagonal the quads are split by), and the others stay.
    /// </summary>
    public static Vector3 Vertex(TerrainData data, in TerrainNode node, int vx, int vz, float morph)
    {
        int step = 1 << node.Level;
        int sx = (node.X * PatchQuads * step) + (vx * step);
        int sz = (node.Z * PatchQuads * step) + (vz * step);
        float height = data.HeightOfSample(sx, sz);
        bool oddX = (vx & 1) != 0;
        bool oddZ = (vz & 1) != 0;
        if ((oddX || oddZ) && morph > 0f)
        {
            float coarse = oddX && oddZ
                ? 0.5f * (data.HeightOfSample(sx - step, sz - step) + data.HeightOfSample(sx + step, sz + step))
                : oddX
                    ? 0.5f * (data.HeightOfSample(sx - step, sz) + data.HeightOfSample(sx + step, sz))
                    : 0.5f * (data.HeightOfSample(sx, sz - step) + data.HeightOfSample(sx, sz + step));
            height += (coarse - height) * morph;
        }

        return new Vector3(sx * data.CellSize, height, sz * data.CellSize);
    }

    /// <summary>The vertex as the draw places it: its morph is worked out from its distance from the camera (<paramref name="origin"/>: the terrain's corner relative to the camera) and the node's borders.</summary>
    public static Vector3 Vertex(TerrainData data, in TerrainNode node, int vx, int vz, Vector3 origin, float rangeScale)
    {
        Vector3 fine = Vertex(data, node, vx, vz, 0f);
        (float start, float end) = TerrainSelector.MorphRange(data, node.Level, rangeScale);
        float morph = EdgeMorph(Morph((origin + fine).Length(), start, end), vx, vz, node.Edges);
        return Vertex(data, node, vx, vz, morph);
    }
}
