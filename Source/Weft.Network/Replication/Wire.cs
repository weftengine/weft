using System;
using System.Buffers.Binary;
using System.Text;

namespace Weft.Network.Replication;

/// <summary>A packet that does not follow the wire format (cut short, a length that does not fit, a number out of range). The receiver drops the packet; nothing else happens.</summary>
internal sealed class WireFormatException : Exception
{
    public WireFormatException(string message)
        : base(message)
    {
    }
}

/// <summary>Writes the replication wire format: little-endian numbers, LEB128 variable-length integers, strings as a length and UTF-8.</summary>
internal sealed class WireWriter
{
    private byte[] _buffer;
    private int _length;

    public WireWriter(int capacity = 256) => _buffer = new byte[Math.Max(16, capacity)];

    public int Length => _length;

    public ReadOnlySpan<byte> Span => new(_buffer, 0, _length);

    public void Clear() => _length = 0;

    /// <summary>Cuts the buffer back to <paramref name="length"/> bytes (the writing of a record that did not fit is taken back).</summary>
    public void Truncate(int length) => _length = length;

    private Span<byte> Reserve(int count)
    {
        if (_length + count > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
        }

        Span<byte> span = _buffer.AsSpan(_length, count);
        _length += count;
        return span;
    }

    public void WriteByte(byte value) => Reserve(1)[0] = value;

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteUInt16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);

    public void WriteInt16(short value) => BinaryPrimitives.WriteInt16LittleEndian(Reserve(2), value);

    public void WriteUInt32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);

    public void WriteInt32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);

    public void WriteUInt64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);

    public void WriteInt64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);

    public void WriteSingle(float value) => BinaryPrimitives.WriteSingleLittleEndian(Reserve(4), value);

    public void WriteDouble(double value) => BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), value);

    /// <summary>An unsigned integer in 7-bit groups, low first; a value under 128 takes one byte.</summary>
    public void WriteVarUInt(ulong value)
    {
        while (value >= 0x80)
        {
            WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        WriteByte((byte)value);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Reserve(bytes.Length));

    /// <summary>The start of a text that takes at most that many bytes, with no character cut in two.</summary>
    public static string Cut(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        Span<byte> bytes = new byte[maxBytes];
        Encoding.UTF8.GetEncoder().Convert(text, bytes, flush: true, out int used, out _, out _);
        return text[..used];
    }

    public void WriteString(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            WriteVarUInt(0);
            return;
        }

        int count = Encoding.UTF8.GetByteCount(text);
        WriteVarUInt((uint)count);
        _ = Encoding.UTF8.GetBytes(text, Reserve(count));
    }

    public byte[] ToArray() => Span.ToArray();
}

/// <summary>Reads what <see cref="WireWriter"/> wrote. Every read checks the bytes left and throws <see cref="WireFormatException"/> when there are not enough.</summary>
internal ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public WireReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
    }

    public readonly int Remaining => _data.Length - _position;

    public readonly int Position => _position;

    public readonly bool AtEnd => _position >= _data.Length;

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _data.Length - _position)
        {
            throw new WireFormatException("the packet ends before its data does");
        }

        ReadOnlySpan<byte> span = _data.Slice(_position, count);
        _position += count;
        return span;
    }

    public byte ReadByte() => Take(1)[0];

    public bool ReadBool() => ReadByte() != 0;

    public ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

    public short ReadInt16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));

    public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

    public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public float ReadSingle() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    public ulong ReadVarUInt()
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            byte b = ReadByte();
            if (shift == 63 && b > 1)
            {
                throw new WireFormatException("a number is too large");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }

        throw new WireFormatException("a number is too long");
    }

    /// <summary>A variable-length integer that has to fit in 32 bits.</summary>
    public uint ReadVarUInt32()
    {
        ulong value = ReadVarUInt();
        return value > uint.MaxValue ? throw new WireFormatException("a number is too large") : (uint)value;
    }

    /// <summary>A count of things still to be read: refused when it is larger than the bytes left could hold (<paramref name="minimumBytesEach"/> each), so a corrupt count cannot ask for a huge allocation.</summary>
    public int ReadCount(int minimumBytesEach = 1)
    {
        uint count = ReadVarUInt32();
        if (count > (uint)(Remaining / Math.Max(1, minimumBytesEach)))
        {
            throw new WireFormatException("a count is larger than the packet");
        }

        return (int)count;
    }

    public ReadOnlySpan<byte> ReadBytes(int count) => Take(count);

    public string ReadString(int maxBytes = 1024)
    {
        uint count = ReadVarUInt32();
        if (count > maxBytes)
        {
            throw new WireFormatException("a string is too long");
        }

        ReadOnlySpan<byte> bytes = Take((int)count);
        return bytes.IsEmpty ? "" : Encoding.UTF8.GetString(bytes);
    }
}
