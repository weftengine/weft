using System;
using System.Buffers.Binary;
using System.IO;
using Weft.Content.Audio;
using Weft.Content.FileSystem;
using Weft.Reflection;

namespace Weft.Audio;

internal static class AudioFiles
{
    /// <summary>Reads a sound file through the game's file system. Only virtual paths (<c>res://</c>, <c>mod://</c>, <c>user://</c>…) are read: a script cannot ask for a file by its place on the disk.</summary>
    public static byte[] Read(VirtualFileSystem? files, string path)
    {
        if (files is null)
        {
            throw new ValueException($"could not load the sound {path}: the audio system has no file system");
        }

        if (!path.Contains("://", StringComparison.Ordinal))
        {
            throw new ValueException($"could not load the sound {path}: sounds are read through the file system (res://…, mod://…, user://…), not from a place on the disk");
        }

        try
        {
            using Stream stream = files.OpenRead(path);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or VfsException)
        {
            throw new ValueException($"could not load the sound {path}: {e.Message}");
        }
    }

    /// <summary>A sound of 16-bit samples as the bytes of a WAV file, for the decoder that streams.</summary>
    public static byte[] WavOf(WsndInfo info, ReadOnlySpan<byte> pcm)
    {
        byte[] wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), (short)info.Channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), info.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), info.SampleRate * info.Channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), (short)(info.Channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav.AsSpan(44));
        return wav;
    }
}
