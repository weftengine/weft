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
/// </remarks>
public sealed class NavMeshData
{
    /// <summary>The first four bytes of a <c>.wnav</c> as a little-endian integer (<c>WNAV</c>).</summary>
    public const uint Magic = 0x56414E57;

    /// <summary>The newest version of the format this engine reads and the one it writes.</summary>
    public const int Version = 1;

    /// <summary>The size of the header, in bytes.</summary>
    public const int HeaderSize = 76;

    private readonly byte[] _mesh;

    /// <summary>Makes the data of a mesh baked with <paramref name="settings"/> in the box centred on <paramref name="centre"/>; <paramref name="mesh"/> is the <c>NVMS</c> bytes (not copied).</summary>
    internal NavMeshData(NavBakeSettings settings, Double3 centre, byte[] mesh)
    {
        Settings = settings;
        Centre = centre;
        _mesh = mesh;
    }

    /// <summary>What the mesh was baked with: the volume's settings and the size of its box.</summary>
    public NavBakeSettings Settings { get; }

    /// <summary>Where the centre of the box was in the world when it was baked (the mesh moves with the volume's entity, so this is for tools).</summary>
    public Double3 Centre { get; }

    /// <summary>The mesh: Recast's tiles in the <c>NVMS</c> layout (<c>Docs/engine/native/native-libraries.md</c>).</summary>
    public ReadOnlySpan<byte> Mesh => _mesh;

    /// <summary>The whole <c>.wnav</c> file: the header and the mesh.</summary>
    public byte[] ToBytes()
    {
        var bytes = new byte[HeaderSize + _mesh.Length];
        Span<byte> at = bytes;
        BinaryPrimitives.WriteUInt32LittleEndian(at, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(at[4..], Version);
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
        if (version != Version)
        {
            throw new ContentException($"{name} is version {version} of the navigation mesh format; this engine reads version {Version}{(version > Version ? ": it was made by a newer engine" : string.Empty)}.");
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
        if (size != bytes.Length - HeaderSize)
        {
            throw new ContentException($"{name} is damaged: its header says the mesh is {size} bytes and the file has {bytes.Length - HeaderSize} after the header.");
        }

        return new NavMeshData(settings, centre, bytes[HeaderSize..].ToArray());
    }

    private static float F(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadSingleLittleEndian(bytes[offset..]);

    private static double D(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadDoubleLittleEndian(bytes[offset..]);

    private static bool IsValid(NavBakeSettings s) =>
        float.IsFinite(s.AgentRadius) && s.AgentRadius > 0 && float.IsFinite(s.AgentHeight) && s.AgentHeight > 0 && float.IsFinite(s.MaxClimb) && s.MaxClimb > 0
        && float.IsFinite(s.MaxSlope) && s.MaxSlope > 0 && s.MaxSlope < 90 && float.IsFinite(s.CellSize) && s.CellSize > 0 && float.IsFinite(s.CellHeight) && s.CellHeight > 0
        && s.TileSize is >= 8 and <= 1024 && float.IsFinite(s.Size.X) && float.IsFinite(s.Size.Y) && float.IsFinite(s.Size.Z) && s.Size.X > 0 && s.Size.Y > 0 && s.Size.Z > 0;
}
