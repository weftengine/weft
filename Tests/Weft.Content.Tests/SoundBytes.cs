using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Weft.Content.Tests;

/// <summary>Sound files made in memory for the tests, so that none needs a fixture on disk: WAV files with the samples a test asks for, and the headers that carry loop points.</summary>
internal static class SoundBytes
{
    /// <summary>A 16-bit PCM WAV file. <paramref name="sample"/> gives the sample of a frame and a channel. <paramref name="loop"/> adds a <c>smpl</c> chunk with a forward loop (the end is the last frame of the loop, as WAV says).</summary>
    public static byte[] Wav(int rate, int channels, int frames, Func<int, int, short> sample, (int Start, int End)? loop = null)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write("RIFF"u8);
        writer.Write(0); // patched below
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        if (loop is { } l)
        {
            writer.Write("smpl"u8);
            writer.Write(36 + 24);
            foreach (int field in new[] { 0, 0, 0, 60, 0, 0, 0 })
            {
                writer.Write(field); // manufacturer, product, sample period, MIDI root note, pitch fraction, SMPTE format and offset
            }

            writer.Write(1); // one loop
            writer.Write(0); // sampler data
            writer.Write(0); // id
            writer.Write(0); // forward
            writer.Write(l.Start);
            writer.Write(l.End);
            writer.Write(0);
            writer.Write(0);
        }

        writer.Write("data"u8);
        writer.Write(frames * channels * 2);
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                writer.Write(sample(f, c));
            }
        }

        writer.Flush();
        byte[] bytes = data.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        return bytes;
    }

    /// <summary>A sine of <paramref name="hertz"/> and a peak of <paramref name="amplitude"/> (0 to 1) in every channel.</summary>
    public static byte[] Sine(int rate, int channels, double seconds, double hertz, double amplitude, (int Start, int End)? loop = null) =>
        Wav(rate, channels, (int)(seconds * rate), (f, _) => (short)Math.Round(Math.Sin(2 * Math.PI * hertz * f / rate) * amplitude * 32768), loop);

    /// <summary>The Vorbis comment block of the tags (<c>NAME=value</c>), as Ogg and FLAC store it.</summary>
    public static byte[] Comments(params string[] tags)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        byte[] vendor = Encoding.UTF8.GetBytes("weft tests");
        writer.Write(vendor.Length);
        writer.Write(vendor);
        writer.Write(tags.Length);
        foreach (string tag in tags)
        {
            byte[] text = Encoding.UTF8.GetBytes(tag);
            writer.Write(text.Length);
            writer.Write(text);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>The first two pages of an Ogg Vorbis file: the identification packet (not a real one: nothing here decodes it) and the comment packet with the tags, which may take several pages' worth of lacing.</summary>
    public static byte[] OggHead(params string[] tags)
    {
        using var file = new MemoryStream();
        WritePage(file, 0, 2, [.. "\u0001vorbis"u8, .. new byte[23]]);
        byte[] comments = [.. "\u0003vorbis"u8, .. Comments(tags), 1];
        WritePage(file, 1, 0, comments);
        return file.ToArray();
    }

    private static void WritePage(Stream file, int sequence, byte headerType, byte[] packet)
    {
        int segments = (packet.Length / 255) + 1;
        byte[] lacing = new byte[segments];
        for (int i = 0; i < segments - 1; i++)
        {
            lacing[i] = 255;
        }

        lacing[^1] = (byte)(packet.Length % 255);
        file.Write("OggS"u8);
        file.WriteByte(0);
        file.WriteByte(headerType);
        file.Write(new byte[8]);
        file.Write(BitConverter.GetBytes(0x1234));
        file.Write(BitConverter.GetBytes(sequence));
        file.Write(new byte[4]); // the checksum: the loop reader does not check it
        file.WriteByte((byte)segments);
        file.Write(lacing);
        file.Write(packet);
    }

    /// <summary>The bytes of a FLAC file with a <c>VORBIS_COMMENT</c> block of <paramref name="tags"/> put after its <c>STREAMINFO</c> (FLAC's metadata has no checksum: the audio frames are as they were).</summary>
    public static byte[] FlacWithTags(byte[] flac, params string[] tags)
    {
        if (!flac.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (flac[4] & 0x7F) != 0)
        {
            throw new ArgumentException("A FLAC file starts with STREAMINFO.", nameof(flac));
        }

        int infoEnd = 4 + 4 + ((flac[5] << 16) | (flac[6] << 8) | flac[7]);
        bool infoWasLast = (flac[4] & 0x80) != 0;
        byte[] comments = Comments(tags);
        using var file = new MemoryStream();
        file.Write(flac.AsSpan(0, infoEnd));
        file.Position = 4;
        file.WriteByte((byte)(flac[4] & 0x7F)); // it is no longer the last
        file.Position = infoEnd;
        file.WriteByte((byte)(4 | (infoWasLast ? 0x80 : 0)));
        file.WriteByte((byte)(comments.Length >> 16));
        file.WriteByte((byte)(comments.Length >> 8));
        file.WriteByte((byte)comments.Length);
        file.Write(comments);
        file.Write(flac.AsSpan(infoEnd));
        return file.ToArray();
    }
}
