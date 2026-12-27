using System.Numerics;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Network.Tests.Replication;

#pragma warning disable CA1051 // The fields of a component are its memory layout.
#pragma warning disable CA1720 // The fields are named for the kind they hold.

/// <summary>A component of the tests with one field of every kind the wire format carries.</summary>
[Component]
public struct Everything
{
    public bool Flag;
    public sbyte Int8;
    public byte UInt8;
    public short Int16;
    public ushort UInt16;
    public int Int32;
    public uint UInt32;
    public long Int64;
    public ulong UInt64;
    public float Float32;
    public double Float64;
    public Vector3 Vector;
    public Double3 Position;
    public Quaternion Rotation;
    public Entity Target;

    [Property(Asset = "thing")]
    public uint Thing;
}

/// <summary>A component that names something in a file.</summary>
[Component]
public struct PartOfFile
{
    [Property(Asset = "part")]
    public uint Part;

    [Property(Asset = "name")]
    public uint Name;
}

[Component]
public struct Health
{
    public int Current;
    public int Max;
}

[Component]
public struct Counter
{
    public int Value;
}

/// <summary>Never sent: it means something only where it is.</summary>
[Component(Local = true)]
public struct LocalNote
{
    public int Value;
}

[Component]
public struct Marker;

#pragma warning restore CA1720
#pragma warning restore CA1051
