using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>
/// The arguments of a remote call on the wire: each value is a tag byte and its data, a table is a list or a record (string keys) of values. An entity is its net id, read back as the entity of this program that has it
/// (nil when it has none). The layouts are in <c>Docs/engine/network-replication.md</c>.
/// </summary>
internal static class CallCodec
{
    private const byte TagNil = 0;
    private const byte TagFalse = 1;
    private const byte TagTrue = 2;
    private const byte TagNumber = 3;
    private const byte TagString = 4;
    private const byte TagVector = 5;
    private const byte TagQuaternion = 6;
    private const byte TagEntity = 7;
    private const byte TagBuffer = 8;
    internal const byte TagList = 9;
    private const byte TagRecord = 10;
    private const byte TagInteger = 11;

    /// <summary>Writes one value. <paramref name="depth"/> is the number of tables it is inside of. A value that cannot be sent is a <see cref="ValueException"/>.</summary>
    public static void Write(WireWriter writer, in Value value, IWireContext context, int depth = 0)
    {
        // Checked for every value, so that a very large argument fails early and does not build a buffer of its own size.
        if (writer.Length > Protocol.MaxCallBytes)
        {
            throw TooLarge();
        }

        switch (value.Kind)
        {
            case ValueKind.Nil:
                writer.WriteByte(TagNil);
                break;
            case ValueKind.Bool:
                writer.WriteByte(value.ToBool() ? TagTrue : TagFalse);
                break;
            case ValueKind.Int:
                long integer = value.ToInt64();
                writer.WriteByte(TagInteger);
                writer.WriteVarUInt((ulong)((integer << 1) ^ (integer >> 63)));
                break;
            case ValueKind.Float:
                writer.WriteByte(TagNumber);
                writer.WriteDouble(value.ToDouble());
                break;
            case ValueKind.String:
                string text = value.ToStringValue();
                if (text.Length > Protocol.MaxCallBytes)
                {
                    throw TooLarge();
                }

                writer.WriteByte(TagString);
                writer.WriteString(text);
                break;
            case ValueKind.Vector3:
                Vector3 vector = value.ToVector3();
                writer.WriteByte(TagVector);
                writer.WriteSingle(vector.X);
                writer.WriteSingle(vector.Y);
                writer.WriteSingle(vector.Z);
                break;
            case ValueKind.Quaternion:
                Quaternion rotation = value.ToQuaternion();
                writer.WriteByte(TagQuaternion);
                writer.WriteSingle(rotation.X);
                writer.WriteSingle(rotation.Y);
                writer.WriteSingle(rotation.Z);
                writer.WriteSingle(rotation.W);
                break;
            case ValueKind.Entity:
                writer.WriteByte(TagEntity);
                writer.WriteVarUInt(context.NetIdOf(value.ToEntity()));
                break;
            case ValueKind.Buffer:
                byte[] bytes = value.ToBuffer();
                if (bytes.Length > Protocol.MaxCallBytes)
                {
                    throw TooLarge();
                }

                writer.WriteByte(TagBuffer);
                writer.WriteVarUInt((uint)bytes.Length);
                writer.WriteBytes(bytes);
                break;
            case ValueKind.List:
                RequireDepth(depth);
                IReadOnlyList<Value> items = value.ToList();
                writer.WriteByte(TagList);
                writer.WriteVarUInt((uint)items.Count);
                foreach (Value item in items)
                {
                    Write(writer, item, context, depth + 1);
                }

                break;
            case ValueKind.Table when value.ToTable() is ScriptRecord record:
                RequireDepth(depth);
                writer.WriteByte(TagRecord);
                writer.WriteVarUInt((uint)record.Fields.Count());
                foreach ((string name, Value field) in record.Fields)
                {
                    writer.WriteString(name);
                    Write(writer, field, context, depth + 1);
                }

                break;
            default:
                throw new ValueException($"a {value.Kind.ToString().ToLowerInvariant()} cannot be sent in a remote call");
        }
    }

    /// <summary>Reads what <see cref="Write"/> wrote.</summary>
    public static Value Read(ref WireReader reader, IWireContext context, int depth = 0)
    {
        byte tag = reader.ReadByte();
        switch (tag)
        {
            case TagNil:
                return default;
            case TagFalse:
                return Value.Bool(false);
            case TagTrue:
                return Value.Bool(true);
            case TagNumber:
                return Value.Float(reader.ReadDouble());
            case TagInteger:
                ulong zigzag = reader.ReadVarUInt();
                return Value.Int((long)(zigzag >> 1) ^ -(long)(zigzag & 1));
            case TagString:
                return Value.String(reader.ReadString(Protocol.MaxCallBytes));
            case TagVector:
                return Value.Vector(new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
            case TagQuaternion:
                return Value.Quat(new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
            case TagEntity:
                Entity entity = context.EntityOf(reader.ReadVarUInt32());
                return entity.IsNull ? default : Value.Entity(entity);
            case TagBuffer:
                return Value.Buffer(reader.ReadBytes(reader.ReadCount(1)).ToArray());
            case TagList:
            {
                RequireDepthRead(depth);
                int count = reader.ReadCount(1);
                var items = new List<Value>(Math.Min(count, 64)); // the count is what the other side says: the list grows with what is really there
                for (int i = 0; i < count; i++)
                {
                    items.Add(Read(ref reader, context, depth + 1));
                }

                return Value.List(items);
            }

            case TagRecord:
            {
                RequireDepthRead(depth);
                int count = reader.ReadCount(2);
                var record = new ScriptRecord();
                for (int i = 0; i < count; i++)
                {
                    string name = reader.ReadString(Protocol.MaxCallBytes);
                    _ = record.With(name, Read(ref reader, context, depth + 1));
                }

                return Value.Table(record);
            }

            default:
                throw new WireFormatException("a remote call has a value of an unknown kind");
        }
    }

    public static ValueException TooLarge() => new($"the arguments of a remote call are too large: the limit is {Protocol.MaxCallBytes} bytes");

    private static void RequireDepth(int depth)
    {
        if (depth >= Protocol.MaxCallDepth)
        {
            throw new ValueException($"a table in a remote call is nested deeper than {Protocol.MaxCallDepth} levels");
        }
    }

    private static void RequireDepthRead(int depth)
    {
        if (depth >= Protocol.MaxCallDepth)
        {
            throw new WireFormatException("a remote call's tables are nested too deep");
        }
    }
}
