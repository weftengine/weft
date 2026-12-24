using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Weft.Rendering;

// The structs terrain.slang reads through pointers (the push constants carry the addresses). Their sizes and field offsets are checked by tests.

/// <summary>The distances of the morph of each level of a terrain (<see cref="TerrainSelector.MorphRange"/>): the start and the end of level <c>i</c> are floats <c>2 * i</c> and <c>2 * i + 1</c>. Room for 10 levels.</summary>
[InlineArray(5)]
public struct TerrainMorphRanges
{
    private Vector4 _element;
}

/// <summary>The layers of a terrain, 8 at most.</summary>
[InlineArray(8)]
public struct TerrainLayerTable
{
    private GpuTerrainLayer _element;
}

/// <summary>One painted layer as the shader reads it: its material (a <see cref="GpuMaterial"/>, by device address) and the metres of ground one repeat of its textures covers. 16 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTerrainLayer
{
    /// <summary>The device address of the layer's <see cref="GpuMaterial"/>.</summary>
    public ulong Material;

    /// <summary>Metres of ground for one repeat of the material's textures.</summary>
    public float Tiling;

    public float Pad;
}

/// <summary>
/// What a draw of a terrain reads (<c>TerrainDraw</c> in <c>terrain.slang</c>): where the terrain is, its maps and layers, and how its levels morph. One is written for every view that draws the terrain in a frame, in
/// the frame's upload arena. 288 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTerrainDraw
{
    /// <summary>xyz: the terrain's -x/-z corner relative to the camera (y: the height of the entity, which the heights are above); w: the length of a side in metres.</summary>
    public Vector4 Origin;

    /// <summary>x: the height in metres of the lowest value of the heightmap; y: the metres from there to the highest; z: the metres between two samples; w: the samples along a side.</summary>
    public Vector4 Heights;

    /// <summary>x: the bindless index of the heightmap (R16 unorm); y: the linear, clamped sampler; z: the map of holes (R8, 0 for none: the index 0 is the white texel); w: the nearest, clamped sampler.</summary>
    public UInt4 Maps;

    /// <summary>x, y: the two splat maps (RGBA8 weights; 0 for none); z: the number of layers; w: <see cref="TerrainDrawFlags"/>.</summary>
    public UInt4 Splats;

    /// <summary>x: the number of levels of the tree; yzw: unused.</summary>
    public Vector4 Misc;

    /// <summary>The morph ranges of the levels (<see cref="TerrainMorphRanges"/>).</summary>
    public TerrainMorphRanges Morph;

    /// <summary>The layers (<see cref="GpuTerrainLayer"/>).</summary>
    public TerrainLayerTable Layers;
}

/// <summary>The bits of <see cref="GpuTerrainDraw.Splats"/>'s w.</summary>
public static class TerrainDrawFlags
{
    /// <summary>The terrain has a map of holes: the passes discard what it says is a hole.</summary>
    public const uint Holes = 1;
}

/// <summary>One patch a view draws: where its corner is relative to the camera (x and z, metres), its level and how it borders its neighbours, and its place in the tree. 16 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTerrainNode
{
    /// <summary>The node's -x/-z corner relative to the camera, in metres: worked out in double and made a float here.</summary>
    public float X;

    public float Z;

    /// <summary>The level in bits 0 to 3 and the <see cref="TerrainEdges"/> in bits 8 to 15.</summary>
    public uint Info;

    /// <summary>The node's column in bits 0 to 15 and row in bits 16 to 31.</summary>
    public uint Grid;
}

/// <summary>
/// The push constants of the terrain's draws (the depth prepass, the sun's cascades and the forward pass): the frame, the first command of an indirect draw (always 0: the first two are what <c>forward_common.slang</c>
/// reads from every pass's push constants), the draw's record, its nodes (one instance of the draw each) and, for a cascade, the view-projection (0 for the camera's, which the frame has). 40 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTerrainPush
{
    /// <summary>Device address of <see cref="GpuFrameData"/>.</summary>
    public ulong Frame;

    /// <summary>0.</summary>
    public ulong Commands;

    /// <summary>Device address of the draw's <see cref="GpuTerrainDraw"/>.</summary>
    public ulong Draw;

    /// <summary>Device address of the draw's <see cref="GpuTerrainNode"/>s.</summary>
    public ulong Nodes;

    /// <summary>Device address of the view-projection matrix of a shadow cascade, 0 for the camera's.</summary>
    public ulong ViewProj;
}

/// <summary>The push constants of the bake of a terrain's colour map (<c>terrain_colormap.slang</c>). 24 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct GpuTerrainColorPush
{
    /// <summary>Device address of the terrain's <see cref="GpuTerrainDraw"/>.</summary>
    public ulong Draw;

    /// <summary>The storage image of the base colour.</summary>
    public uint Color;

    /// <summary>The storage image of the roughness (green) and metalness (blue).</summary>
    public uint Surface;

    /// <summary>The width and height of the images.</summary>
    public uint Size;

    /// <summary>Unused.</summary>
    public uint Pad;
}
