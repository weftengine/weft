using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Weft.Content;

/// <summary>The binary buffer and the accessors of a <c>.glb</c> that is made in memory.</summary>
internal sealed class GlbWriter
{
    public const int UnsignedShort = 5123;
    public const int UnsignedInt = 5125;
    public const int Float = 5126;

    private readonly ArrayBufferWriter<byte> _bin = new();
    private readonly List<(int Offset, int Length, int ComponentType, int Count, string Type, Vector3? Min, Vector3? Max)> _accessors = [];

    /// <summary>Appends <paramref name="items"/> and returns the number of the accessor that reads them.</summary>
    public int Add<T>(ReadOnlySpan<T> items, int componentType, int count, string type, Vector3? min = null, Vector3? max = null)
        where T : unmanaged
    {
        while ((_bin.WrittenCount & 3) != 0)
        {
            _bin.Write([(byte)0]);
        }

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(items); // every platform of the engine is little-endian, as glTF is
        _accessors.Add((_bin.WrittenCount, bytes.Length, componentType, count, type, min, max));
        _bin.Write(bytes);
        return _accessors.Count - 1;
    }

    /// <summary>Writes <c>accessors</c>, <c>bufferViews</c> and <c>buffers</c> into the document.</summary>
    public void WriteBuffers(Utf8JsonWriter json)
    {
        if (_accessors.Count == 0)
        {
            return;
        }

        json.WriteStartArray("accessors");
        for (int i = 0; i < _accessors.Count; i++)
        {
            (_, _, int componentType, int count, string type, Vector3? min, Vector3? max) = _accessors[i];
            json.WriteStartObject();
            json.WriteNumber("bufferView", i);
            json.WriteNumber("componentType", componentType);
            json.WriteNumber("count", count);
            json.WriteString("type", type);
            WriteBound(json, "min", min);
            WriteBound(json, "max", max);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartArray("bufferViews");
        foreach ((int offset, int length, _, _, _, _, _) in _accessors)
        {
            json.WriteStartObject();
            json.WriteNumber("buffer", 0);
            json.WriteNumber("byteOffset", offset);
            json.WriteNumber("byteLength", length);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartArray("buffers");
        json.WriteStartObject();
        json.WriteNumber("byteLength", _bin.WrittenCount);
        json.WriteEndObject();
        json.WriteEndArray();
    }

    /// <summary>The <c>.glb</c> of a JSON document and the buffer.</summary>
    public byte[] Finish(ArrayBufferWriter<byte> json)
    {
        int jsonLength = (json.WrittenCount + 3) & ~3;
        int binLength = (_bin.WrittenCount + 3) & ~3;
        var file = new byte[checked(12 + 8 + jsonLength + (binLength > 0 ? 8 + binLength : 0))];
        Span<byte> at = file;
        "glTF"u8.CopyTo(at);
        BinaryPrimitives.WriteInt32LittleEndian(at[4..], 2);
        BinaryPrimitives.WriteInt32LittleEndian(at[8..], file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(at[12..], jsonLength);
        "JSON"u8.CopyTo(at[16..]);
        json.WrittenSpan.CopyTo(at[20..]);
        at[(20 + json.WrittenCount)..(20 + jsonLength)].Fill((byte)' ');
        if (binLength > 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(at[(20 + jsonLength)..], binLength);
            "BIN\0"u8.CopyTo(at[(24 + jsonLength)..]);
            _bin.WrittenSpan.CopyTo(at[(28 + jsonLength)..]);
        }

        return file;
    }

    private static void WriteBound(Utf8JsonWriter json, string name, Vector3? value)
    {
        if (value is { } v)
        {
            json.WriteStartArray(name);
            json.WriteNumberValue(v.X);
            json.WriteNumberValue(v.Y);
            json.WriteNumberValue(v.Z);
            json.WriteEndArray();
        }
    }
}
