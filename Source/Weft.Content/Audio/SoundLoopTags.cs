using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Weft.Content.Audio;

/// <summary>
/// Reads the loop points a sound file declares itself: the <c>smpl</c> chunk of a WAV file, and the <c>LOOPSTART</c>, <c>LOOPEND</c> and <c>LOOPLENGTH</c> comments (also spelled <c>LOOP_START</c>…) of Ogg Vorbis and FLAC files,
/// the way sound tools write them. A file that declares none, or one this does not understand, has none: it never fails (the file is untrusted, and the declaration is a convenience, so every size is checked against
/// the bytes there are, and a file that is odd in any way is read as having no loop).
/// </summary>
internal static class SoundLoopTags
{
    /// <summary>The most bytes of an Ogg file looked at to find its comment header (a header that is further in, or bigger, is not read).</summary>
    private const int MaxOggHeaderBytes = 1 << 20;

    /// <summary>The most comments of a file that are looked at.</summary>
    private const int MaxComments = 4096;

    /// <summary>The most chunks of a WAV file that are looked at.</summary>
    private const int MaxChunks = 4096;

    /// <summary>
    /// The loop a file declares, in frames: <paramref name="start"/> and <paramref name="end"/> (the frame after the last one of the loop; -1 when the file gives a start and no end: the loop runs to the end of the sound).
    /// False when it declares none.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> file, out long start, out long end)
    {
        start = 0;
        end = -1;
        if (file.Length >= 12 && file[..4].SequenceEqual("RIFF"u8) && file.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return TryReadWav(file, out start, out end);
        }

        if (file.Length >= 4 && file[..4].SequenceEqual("fLaC"u8))
        {
            return TryReadFlac(file, out start, out end);
        }

        if (file.Length >= 4 && file[..4].SequenceEqual("OggS"u8))
        {
            return TryReadOgg(file, out start, out end);
        }

        return false;
    }

    // ---- WAV: the smpl chunk ----------------------------------------------------------------------------------------------------

    private static bool TryReadWav(ReadOnlySpan<byte> file, out long start, out long end)
    {
        start = 0;
        end = -1;
        long position = 12; // a long: a chunk that claims four billion bytes moves it past the end of the file, and the loop must see that
        for (int chunk = 0; chunk < MaxChunks && position + 8 <= file.Length; chunk++)
        {
            int at = (int)position;
            ReadOnlySpan<byte> id = file.Slice(at, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 4)..]);
            int body = at + 8;
            if (id.SequenceEqual("smpl"u8))
            {
                // 36 bytes of header (the loop count is the 8th number), then 24 bytes a loop: id, type, start, end, fraction, play count.
                if (size < 36 || body + 36 > file.Length)
                {
                    return false;
                }

                uint count = BinaryPrimitives.ReadUInt32LittleEndian(file[(body + 28)..]);
                for (int i = 0; i < count && body + 36 + ((i + 1L) * 24) <= file.Length && 36 + ((i + 1L) * 24) <= size; i++)
                {
                    ReadOnlySpan<byte> loop = file.Slice(body + 36 + (i * 24), 24);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(loop[4..]) != 0)
                    {
                        continue; // forward loops only: a ping-pong or backward loop is not what the engine plays
                    }

                    start = BinaryPrimitives.ReadUInt32LittleEndian(loop[8..]);
                    end = (long)BinaryPrimitives.ReadUInt32LittleEndian(loop[12..]) + 1; // the file's end is the last frame of the loop: ours is the one after
                    return true;
                }

                return false;
            }

            position = body + size + (size & 1);
        }

        return false;
    }

    // ---- FLAC: a VORBIS_COMMENT metadata block -----------------------------------------------------------------------------------

    private static bool TryReadFlac(ReadOnlySpan<byte> file, out long start, out long end)
    {
        start = 0;
        end = -1;
        int at = 4;
        for (int block = 0; block < MaxChunks && at + 4 <= file.Length; block++)
        {
            bool last = (file[at] & 0x80) != 0;
            int type = file[at] & 0x7F;
            int size = (file[at + 1] << 16) | (file[at + 2] << 8) | file[at + 3];
            int body = at + 4;
            if (body + size > file.Length)
            {
                return false;
            }

            if (type == 4)
            {
                return TryReadComments(file.Slice(body, size), out start, out end);
            }

            if (last)
            {
                return false;
            }

            at = body + size;
        }

        return false;
    }

    // ---- Ogg: the second packet of the first stream is the comment header ---------------------------------------------------------

    private static bool TryReadOgg(ReadOnlySpan<byte> file, out long start, out long end)
    {
        start = 0;
        end = -1;
        file = file[..Math.Min(file.Length, MaxOggHeaderBytes)];
        using var packet = new System.IO.MemoryStream();
        int packets = 0;
        int at = 0;
        uint serial = 0;
        while (at + 27 <= file.Length && file.Slice(at, 4).SequenceEqual("OggS"u8))
        {
            int segments = file[at + 26];
            if (at + 27 + segments > file.Length)
            {
                return false;
            }

            uint pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(file[(at + 14)..]);
            if (packets == 0 && packet.Length == 0)
            {
                serial = pageSerial;
            }
            else if (pageSerial != serial)
            {
                return false;
            }

            int body = at + 27 + segments;
            int cursor = body;
            for (int s = 0; s < segments; s++)
            {
                int lacing = file[at + 27 + s];
                if (cursor + lacing > file.Length)
                {
                    return false;
                }

                packet.Write(file.Slice(cursor, lacing));
                cursor += lacing;
                if (lacing < 255)
                {
                    packets++;
                    if (packets == 2)
                    {
                        // Vorbis: 0x03 'vorbis' and the comments; Opus: 'OpusTags'.
                        ReadOnlySpan<byte> header = packet.GetBuffer().AsSpan(0, (int)packet.Length);
                        if (header.Length > 7 && header[0] == 3 && header.Slice(1, 6).SequenceEqual("vorbis"u8))
                        {
                            return TryReadComments(header[7..], out start, out end);
                        }

                        return header.Length > 8 && header[..8].SequenceEqual("OpusTags"u8) && TryReadComments(header[8..], out start, out end);
                    }

                    packet.SetLength(0);
                }
            }

            at = cursor;
        }

        return false;
    }

    // ---- Vorbis comments --------------------------------------------------------------------------------------------------------

    private static bool TryReadComments(ReadOnlySpan<byte> block, out long start, out long end)
    {
        start = 0;
        end = -1;
        if (block.Length < 8)
        {
            return false;
        }

        long vendor = BinaryPrimitives.ReadUInt32LittleEndian(block);
        long at = 4 + vendor;
        if (at + 4 > block.Length)
        {
            return false;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(block[(int)at..]);
        at += 4;
        long? loopStart = null;
        long? loopEnd = null;
        long? loopLength = null;
        for (uint i = 0; i < count && i < MaxComments && at + 4 <= block.Length; i++)
        {
            long length = BinaryPrimitives.ReadUInt32LittleEndian(block[(int)at..]);
            at += 4;
            if (at + length > block.Length)
            {
                break;
            }

            ReadOnlySpan<byte> comment = block.Slice((int)at, (int)length);
            at += length;
            int equals = comment.IndexOf((byte)'=');
            if (equals <= 0 || equals > 32)
            {
                continue;
            }

            string key = Encoding.ASCII.GetString(comment[..equals]).ToUpperInvariant();
            if (key is not ("LOOPSTART" or "LOOP_START" or "LOOPEND" or "LOOP_END" or "LOOPLENGTH" or "LOOP_LENGTH"))
            {
                continue;
            }

            if (!long.TryParse(Encoding.UTF8.GetString(comment[(equals + 1)..]).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value > int.MaxValue)
            {
                continue;
            }

            switch (key)
            {
                case "LOOPSTART" or "LOOP_START":
                    loopStart = value;
                    break;
                case "LOOPEND" or "LOOP_END":
                    loopEnd = value;
                    break;
                default:
                    loopLength = value;
                    break;
            }
        }

        if (loopStart is null && loopLength is null && loopEnd is null)
        {
            return false;
        }

        start = loopStart ?? 0;
        end = loopLength is { } len ? start + len : loopEnd ?? -1;
        return true;
    }
}
