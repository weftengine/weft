using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Weft.Core.Numerics;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>What the codec cannot know by itself: how entities and assets are named on the wire.</summary>
internal interface IWireContext
{
    /// <summary>The net id of an entity (0 for none, and for an entity that is not replicated).</summary>
    uint NetIdOf(Entity entity);

    /// <summary>The entity of this program that a net id names (null for 0 and for an id that is not known).</summary>
    Entity EntityOf(uint netId);

    /// <summary>Writes what the asset handle names: its UID, or its path when it has none.</summary>
    void WriteAsset(WireWriter writer, FieldDef field, uint handle);

    /// <summary>Reads what <see cref="WriteAsset"/> wrote and finds the handle it names in this program (0 when it is not found).</summary>
    uint ReadAsset(ref WireReader reader, FieldDef field);
}

/// <summary>
/// Writes and reads one component field by field, by the <see cref="FieldKind"/> of each: integers and floats as they are, a <c>Double3</c> as three doubles, a rotation in 7 bytes (smallest-three, 16 bit), an
/// entity as a net id and an asset handle as the asset's UID. The layout is the registry's field order, so both sides agree as long as they have the same component (the handshake checks it by <see cref="LayoutHash"/>).
/// </summary>
internal static unsafe class ComponentCodec
{
    /// <summary>The wire size of a rotation: its mode byte and three 16-bit numbers.</summary>
    public const int QuaternionBytes = 7;

    private const float ComponentRange = 0.70710678f; // the largest value the three smaller components of a unit quaternion can have

    private static readonly ConditionalWeakTable<ComponentInfo, FieldDef[]> s_behaviourFields = new();

    /// <summary>
    /// The fields of a component that go on the wire: every one, except for a behaviour's component, whose properties go only when the behaviour declared them <c>replicated = true</c> (its <c>enabled</c> flag and
    /// the rest are the program's own).
    /// </summary>
    public static IReadOnlyList<FieldDef> WireFields(ComponentInfo info) =>
        !info.IsBehaviour ? info.Fields : s_behaviourFields.GetValue(info, static known => [.. known.Fields.Where(static field => field.Meta is { Replicated: true })]);

    /// <summary>Whether replication sends the component at all: not a local one, and a behaviour's only when it has a property that is replicated.</summary>
    public static bool IsReplicable(ComponentInfo info) => !info.IsLocal && (!info.IsBehaviour || WireFields(info).Count > 0);

    /// <summary>Whether the wire form of a component follows from its bytes alone: no field names an entity or an asset.</summary>
    public static bool IsPlain(ComponentInfo info) => !WireFields(info).Any(static field => field.Kind is FieldKind.Entity or FieldKind.AssetRef);

    /// <summary>Writes the component at <paramref name="data"/> (a tag writes nothing).</summary>
    public static void Encode(ComponentInfo info, byte* data, WireWriter writer, IWireContext context)
    {
        IReadOnlyList<FieldDef> fields = WireFields(info);
        for (int i = 0; i < fields.Count; i++) // no enumerator: the server does this for every entity on every tick
        {
            FieldDef field = fields[i];
            byte* p = data + field.Offset;
            switch (field.Kind)
            {
                case FieldKind.Bool: writer.WriteByte(*p != 0 ? (byte)1 : (byte)0); break;
                case FieldKind.Int8:
                case FieldKind.UInt8: writer.WriteByte(*p); break;
                case FieldKind.Int16:
                case FieldKind.UInt16: writer.WriteUInt16(Unsafe.ReadUnaligned<ushort>(p)); break;
                case FieldKind.Int32:
                case FieldKind.UInt32: writer.WriteUInt32(Unsafe.ReadUnaligned<uint>(p)); break;
                case FieldKind.Int64:
                case FieldKind.UInt64: writer.WriteUInt64(Unsafe.ReadUnaligned<ulong>(p)); break;
                case FieldKind.Float32: writer.WriteSingle(Unsafe.ReadUnaligned<float>(p)); break;
                case FieldKind.Float64: writer.WriteDouble(Unsafe.ReadUnaligned<double>(p)); break;
                case FieldKind.Vector3:
                {
                    Vector3 v = Unsafe.ReadUnaligned<Vector3>(p);
                    writer.WriteSingle(v.X);
                    writer.WriteSingle(v.Y);
                    writer.WriteSingle(v.Z);
                    break;
                }

                case FieldKind.Double3:
                {
                    Double3 v = Unsafe.ReadUnaligned<Double3>(p);
                    writer.WriteDouble(v.X);
                    writer.WriteDouble(v.Y);
                    writer.WriteDouble(v.Z);
                    break;
                }

                case FieldKind.Quaternion: WriteQuaternion(writer, Unsafe.ReadUnaligned<Quaternion>(p)); break;
                case FieldKind.Entity: writer.WriteVarUInt(context.NetIdOf(new Entity(Unsafe.ReadUnaligned<ulong>(p)))); break;
                default: context.WriteAsset(writer, field, Unsafe.ReadUnaligned<uint>(p)); break; // AssetRef
            }
        }
    }

    /// <summary>
    /// Reads a component written by <see cref="Encode"/> into <paramref name="destination"/> (<c>info.Size</c> bytes). The payload must be used up exactly: a different length means the sender's component is not
    /// this one, and <see cref="WireFormatException"/> says so. Nothing is written when it throws. The fields that do not go on the wire (<see cref="WireFields"/>) keep what <paramref name="destination"/> has.
    /// </summary>
    public static void Decode(ComponentInfo info, ReadOnlySpan<byte> payload, byte* destination, IWireContext context)
    {
        Span<byte> scratch = info.Size <= 512 ? stackalloc byte[info.Size] : new byte[info.Size];
        new ReadOnlySpan<byte>(destination, info.Size).CopyTo(scratch);
        var reader = new WireReader(payload);
        fixed (byte* data = scratch)
        {
            foreach (FieldDef field in WireFields(info))
            {
                byte* p = data + field.Offset;
                switch (field.Kind)
                {
                    case FieldKind.Bool: *p = reader.ReadByte() != 0 ? (byte)1 : (byte)0; break;
                    case FieldKind.Int8:
                    case FieldKind.UInt8: *p = reader.ReadByte(); break;
                    case FieldKind.Int16:
                    case FieldKind.UInt16: Unsafe.WriteUnaligned(p, reader.ReadUInt16()); break;
                    case FieldKind.Int32:
                    case FieldKind.UInt32: Unsafe.WriteUnaligned(p, reader.ReadUInt32()); break;
                    case FieldKind.Int64:
                    case FieldKind.UInt64: Unsafe.WriteUnaligned(p, reader.ReadUInt64()); break;
                    case FieldKind.Float32: Unsafe.WriteUnaligned(p, reader.ReadSingle()); break;
                    case FieldKind.Float64: Unsafe.WriteUnaligned(p, reader.ReadDouble()); break;
                    case FieldKind.Vector3: Unsafe.WriteUnaligned(p, new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle())); break;
                    case FieldKind.Double3:
                    {
                        double x = reader.ReadDouble();
                        double y = reader.ReadDouble();
                        double z = reader.ReadDouble();
                        Unsafe.WriteUnaligned(p, new Double3(x, y, z));
                        break;
                    }

                    case FieldKind.Quaternion: Unsafe.WriteUnaligned(p, ReadQuaternion(ref reader)); break;
                    case FieldKind.Entity: Unsafe.WriteUnaligned(p, context.EntityOf(reader.ReadVarUInt32()).Id); break;
                    default: Unsafe.WriteUnaligned(p, context.ReadAsset(ref reader, field)); break;
                }
            }
        }

        if (!reader.AtEnd)
        {
            throw new WireFormatException($"{info.Name} has bytes left over: the sender's component is not this one");
        }

        scratch.CopyTo(new Span<byte>(destination, info.Size));
    }

    /// <summary>A hash of a component's shape (its name, and each field's name and kind), compared by the handshake of a component so that two programs that have a component of one name but another layout do not read each other's bytes.</summary>
    public static uint LayoutHash(ComponentInfo info)
    {
        uint hash = 2166136261;
        hash = Mix(hash, info.Name);
        foreach (FieldDef field in WireFields(info))
        {
            hash = Mix(hash, field.Name);
            hash = (hash ^ (uint)field.Kind) * 16777619;
        }

        return hash;

        static uint Mix(uint h, string text)
        {
            foreach (char c in text)
            {
                h = (h ^ c) * 16777619;
            }

            return (h ^ 0xFF) * 16777619;
        }
    }

    // ---- Rotations ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes a rotation as the index of its largest component (0 to 3) and the other three, each as a 16-bit number over -0.7071 to 0.7071: the largest one is rebuilt from them (the quaternion is a unit one). The
    /// sign is chosen so that the largest is positive (q and -q are the same rotation). A quaternion that is not a unit one (zeroed, or not normalised) is written whole after the byte 4.
    /// The error of a component is under 5e-5.
    /// </summary>
    public static void WriteQuaternion(WireWriter writer, Quaternion q)
    {
        float lengthSquared = (q.X * q.X) + (q.Y * q.Y) + (q.Z * q.Z) + (q.W * q.W);
        if (!(MathF.Abs(lengthSquared - 1f) < 0.001f))
        {
            writer.WriteByte(4);
            writer.WriteSingle(q.X);
            writer.WriteSingle(q.Y);
            writer.WriteSingle(q.Z);
            writer.WriteSingle(q.W);
            return;
        }

        Span<float> c = [q.X, q.Y, q.Z, q.W];
        int largest = 0;
        for (int i = 1; i < 4; i++)
        {
            if (MathF.Abs(c[i]) > MathF.Abs(c[largest]))
            {
                largest = i;
            }
        }

        float sign = c[largest] < 0 ? -1f : 1f;
        writer.WriteByte((byte)largest);
        for (int i = 0; i < 4; i++)
        {
            if (i == largest)
            {
                continue;
            }

            float scaled = Math.Clamp(c[i] * sign / ComponentRange, -1f, 1f) * short.MaxValue;
            writer.WriteInt16((short)MathF.Round(scaled));
        }
    }

    /// <summary>Reads a rotation written by <see cref="WriteQuaternion"/>.</summary>
    public static Quaternion ReadQuaternion(ref WireReader reader)
    {
        byte mode = reader.ReadByte();
        if (mode == 4)
        {
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            float z = reader.ReadSingle();
            float w = reader.ReadSingle();
            return new Quaternion(x, y, z, w);
        }

        if (mode > 3)
        {
            throw new WireFormatException("a rotation has an unknown form");
        }

        Span<float> c = stackalloc float[4];
        float sum = 0;
        for (int i = 0; i < 4; i++)
        {
            if (i == mode)
            {
                continue;
            }

            c[i] = reader.ReadInt16() / (float)short.MaxValue * ComponentRange;
            sum += c[i] * c[i];
        }

        c[mode] = MathF.Sqrt(MathF.Max(0f, 1f - sum));
        return new Quaternion(c[0], c[1], c[2], c[3]);
    }
}
