using System;
using System.Buffers.Binary;
using System.Numerics;
using Weft.Content;
using Weft.Core.Numerics;

namespace Weft.Navigation;

/// <summary>
/// A baked navigation mesh as a <c>.wnav</c> file holds it: the settings it was baked with, the box and its centre, and the mesh itself (Recast's tiles, the <c>NVMS</c> bytes of <c>nv_navmesh_serialize</c>). It is immutable and
/// has no native resources: <see cref="NavigationSystem"/> makes the navmesh a query uses from the bytes.
/// </summary>
/// <remarks>
/// Layout of version 1, little-endian: <c>u32</c> magic <c>WNAV</c>, <c>u32</c> version, <c>f32</c> agent radius, height, max climb, max slope, cell size and cell height, <c>i32</c> tile size, <c>f32 x 3</c> the box's size,
/// <c>f64 x 3</c> the centre of the box when it was baked, <c>u32</c> the size of the mesh, then the mesh. The polygons' query flags are baked into the tiles: the flag of an area <c>a</c> is <c>1</c> (walk) with bit <c>a</c> set
/// for the areas 1 to 15 (so that a query can leave one of those out), and the plain walk flag for the others. The same world and settings always give the same bytes (<see cref="NavMeshBaker"/>).
/// Version 2 is what a <see cref="NavMeshVolume.Dynamic"/> volume writes: the same header and the mesh (empty: the navmesh is built from the layers when the file is loaded), then <c>u32</c> the number of layers and each
/// layer as a <c>u32</c> size and its bytes (the tile cache's layers, in the order of the grid). A static volume still writes version 1, so older engines read it; this engine reads both.
/// </remarks>
public sealed class NavMeshData
{
    /// <summary>The first four bytes of a <c>.wnav</c> as a little-endian integer (<c>WNAV</c>).</summary>
    public const uint Magic = 0x56414E57;

    /// <summary>The newest version of the format this engine reads and writes (a static mesh is written as version 1, a dynamic one as version 2).</summary>
    public const int Version = 2;

    /// <summary>The size of the header, in bytes.</summary>
    public const int HeaderSize = 76;

    private readonly byte[] _mesh;
    private readonly byte[][]? _layers;

    /// <summary>Makes the data of a mesh baked with <paramref name="settings"/> in the box centred on <paramref name="centre"/>; <paramref name="mesh"/> is the <c>NVMS</c> bytes (not copied). <paramref name="layers"/> are the tile cache layers of a dynamic mesh (then the mesh is empty).</summary>
    internal NavMeshData(NavBakeSettings settings, Double3 centre, byte[] mesh, byte[][]? layers = null)
    {
        Settings = settings with { Dynamic = layers is not null };
        Centre = centre;
        _mesh = mesh;
        _layers = layers;
    }

    /// <summary>What the mesh was baked with: the volume's settings and the size of its box.</summary>
    public NavBakeSettings Settings { get; }

    /// <summary>Where the centre of the box was in the world when it was baked (the mesh moves with the volume's entity, so this is for tools).</summary>
    public Double3 Centre { get; }

    /// <summary>The mesh: Recast's tiles in the <c>NVMS</c> layout (<c>Docs/engine/native/native-libraries.md</c>).</summary>
    public ReadOnlySpan<byte> Mesh => _mesh;

    /// <summary>True for the data of a <see cref="NavMeshVolume.Dynamic"/> volume: tile cache layers that the navmesh is built from (and that obstacles carve), not a finished mesh.</summary>
    public bool IsDynamic => _layers is not null;

    /// <summary>How many tile cache layers a dynamic mesh has (0 for a static one).</summary>
    public int LayerCount => _layers?.Length ?? 0;

    /// <summary>The tile cache layers of a dynamic mesh, in the order of the grid (empty for a static one).</summary>
    internal ReadOnlySpan<byte[]> Layers => _layers;

    /// <summary>The whole <c>.wnav</c> file: the header and the mesh (and for a dynamic mesh the layers).</summary>
    public byte[] ToBytes()
    {
        int layersSize = 0;
        if (_layers is not null)
        {
            layersSize = 4;
            foreach (byte[] layer in _layers)
            {
                layersSize += 4 + layer.Length;
            }
        }

        var bytes = new byte[HeaderSize + _mesh.Length + layersSize];
        Span<byte> at = bytes;
        BinaryPrimitives.WriteUInt32LittleEndian(at, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(at[4..], _layers is null ? 1u : 2u);
        float[] numbers = [Settings.AgentRadius, Settings.AgentHeight, Settings.MaxClimb, Settings.MaxSlope, Settings.CellSize, Settings.CellHeight];
        for (int i = 0; i < numbers.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(at[(8 + (i * 4))..], numbers[i]);
        }

        BinaryPrimitives.WriteInt32LittleEndian(at[32..], Settings.TileSize);
        BinaryPrimitives.WriteSingleLittleEndian(at[36..], Settings.Size.X);
        BinaryPrimitives.WriteSingleLittleEndian(at[40..], Settings.Size.Y);
        BinaryPrimitives.WriteSingleLittleEndian(at[44..], Settings.Size.Z);
        BinaryPrimitives.WriteDoubleLittleEndian(at[48..], Centre.X);
        BinaryPrimitives.WriteDoubleLittleEndian(at[56..], Centre.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(at[64..], Centre.Z);
        BinaryPrimitives.WriteUInt32LittleEndian(at[72..], (uint)_mesh.Length);
        _mesh.CopyTo(at[HeaderSize..]);
        if (_layers is not null)
        {
            int offset = HeaderSize + _mesh.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(at[offset..], (uint)_layers.Length);
            offset += 4;
            foreach (byte[] layer in _layers)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(at[offset..], (uint)layer.Length);
                layer.CopyTo(at[(offset + 4)..]);
                offset += 4 + layer.Length;
            }
        }

        return bytes;
    }

    /// <summary>Reads a <c>.wnav</c> file.</summary>
    /// <param name="bytes">The file.</param>
    /// <param name="name">What the file is called in a message (its path).</param>
    /// <exception cref="ContentException">The bytes are not a navigation mesh file of a version this engine reads: a bad magic, a version it does not know, a truncated file or settings that are not numbers.</exception>
    public static NavMeshData Parse(ReadOnlySpan<byte> bytes, string name = "the navigation mesh")
    {
        if (bytes.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic)
        {
            throw new ContentException($"{name} is not a navigation mesh file (it does not start with WNAV).");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        if (version is not (1 or 2))
        {
            throw new ContentException($"{name} is version {version} of the navigation mesh format; this engine reads versions 1 to {Version}{(version > Version ? ": it was made by a newer engine" : string.Empty)}.");
        }

        if (bytes.Length < HeaderSize)
        {
            throw new ContentException($"{name} is cut short: its header needs {HeaderSize} bytes and it has {bytes.Length}.");
        }

        var settings = new NavBakeSettings(F(bytes, 8), F(bytes, 12), F(bytes, 16), F(bytes, 20), F(bytes, 24), F(bytes, 28), BinaryPrimitives.ReadInt32LittleEndian(bytes[32..]), new Vector3(F(bytes, 36), F(bytes, 40), F(bytes, 44)));
        var centre = new Double3(D(bytes, 48), D(bytes, 56), D(bytes, 64));
        if (!IsValid(settings) || !double.IsFinite(centre.X) || !double.IsFinite(centre.Y) || !double.IsFinite(centre.Z))
        {
            throw new ContentException($"{name} has settings that are not valid numbers.");
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[72..]);
        if (version == 1 ? size != bytes.Length - HeaderSize : size > bytes.Length - HeaderSize)
        {
            throw new ContentException($"{name} is damaged: its header says the mesh is {size} bytes and the file has {bytes.Length - HeaderSize} after the header.");
        }

        byte[] mesh = bytes.Slice(HeaderSize, (int)size).ToArray();
        return new NavMeshData(settings, centre, mesh, version == 2 ? ReadLayers(bytes[(HeaderSize + (int)size)..], name) : null);
    }

    private static byte[][] ReadLayers(ReadOnlySpan<byte> bytes, string name)
    {
        if (bytes.Length < 4)
        {
            throw new ContentException($"{name} is cut short: it has no list of layers.");
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (count > (bytes.Length - 4) / 4)
        {
            throw new ContentException($"{name} is damaged: it says it has {count} layers and is too short for them.");
        }

        var layers = new byte[count][];
        int offset = 4;
        for (int i = 0; i < layers.Length; i++)
        {
            if (bytes.Length - offset < 4)
            {
                throw new ContentException($"{name} is cut short: layer {i} has no size.");
            }

            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
            offset += 4;
            if (size > bytes.Length - offset)
            {
                throw new ContentException($"{name} is cut short: layer {i} needs {size} bytes and the file has {bytes.Length - offset}.");
            }

            layers[i] = bytes.Slice(offset, (int)size).ToArray();
            offset += (int)size;
        }

        if (offset != bytes.Length)
        {
            throw new ContentException($"{name} is damaged: {bytes.Length - offset} bytes follow its last layer.");
        }

        return layers;
    }

    private static float F(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadSingleLittleEndian(bytes[offset..]);

    private static double D(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadDoubleLittleEndian(bytes[offset..]);

    private static bool IsValid(NavBakeSettings s) =>
        float.IsFinite(s.AgentRadius) && s.AgentRadius > 0 && float.IsFinite(s.AgentHeight) && s.AgentHeight > 0 && float.IsFinite(s.MaxClimb) && s.MaxClimb > 0
        && float.IsFinite(s.MaxSlope) && s.MaxSlope > 0 && s.MaxSlope < 90 && float.IsFinite(s.CellSize) && s.CellSize > 0 && float.IsFinite(s.CellHeight) && s.CellHeight > 0
        && s.TileSize is >= 8 and <= 1024 && float.IsFinite(s.Size.X) && float.IsFinite(s.Size.Y) && float.IsFinite(s.Size.Z) && s.Size.X > 0 && s.Size.Y > 0 && s.Size.Z > 0;
}
