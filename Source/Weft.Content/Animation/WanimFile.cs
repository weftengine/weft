using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content.Formats;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>
/// Binary animation clip format (<c>.wanim</c>) on Weft's shared <see cref="BinaryAsset"/> container (magic <c>WANM</c>, version 1).
/// Stores a <see cref="AnimationClipData"/> with a <c>META</c> block (name, duration, channel descriptors) and a <c>DATA</c> block (packed timestamps and values).
/// </summary>
public static class WanimFile
{
    /// <summary>The magic of the format, <c>WANM</c>.</summary>
    public static readonly uint Magic = BinaryAsset.Fourcc("WANM");

    /// <summary>Current format version.</summary>
    public const int FormatVersion = 1;

    /// <summary>Maximum channels in one clip.</summary>
    public const int MaxChannels = 4096;

    /// <summary>Maximum keyframes in one channel.</summary>
    public const int MaxKeyframesPerChannel = 1_000_000;

    /// <summary>Maximum total floats in the <c>DATA</c> block.</summary>
    public const int MaxTotalFloats = 16_000_000;

    /// <summary>Maximum UTF-8 bytes of a clip or target name.</summary>
    public const int MaxNameLength = 256;

    /// <summary>Encodes <paramref name="clip"/> into a <c>.wanim</c> binary container.</summary>
    public static byte[] Write(AnimationClipData clip, AssetUid uid = default)
    {
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.Channels.Count > MaxChannels)
        {
            throw new ContentException($"Animation '{clip.Name}' has {clip.Channels.Count} channels, exceeding {MaxChannels}.");
        }

        using var metaStream = new MemoryStream();
        using var dataStream = new MemoryStream();
        using (var meta = new BinaryWriter(metaStream, Encoding.UTF8, leaveOpen: true))
        {
            WriteString(meta, clip.Name);
            meta.Write(clip.Duration);
            meta.Write(clip.Channels.Count);

            int floatOffset = 0;
            foreach (AnimationChannelData ch in clip.Channels)
            {
                meta.Write(ch.TargetIndex);
                WriteString(meta, ch.TargetName);
                meta.Write((byte)ch.Path);
                meta.Write((byte)ch.Interpolation);
                meta.Write(ch.ComponentsPerValue);
                meta.Write(ch.Times.Length);
                meta.Write(ch.Values.Length);
                meta.Write(floatOffset);

                WriteFloats(dataStream, ch.Times);
                WriteFloats(dataStream, ch.Values);
                floatOffset += ch.Times.Length + ch.Values.Length;
            }
        }

        var writer = new BinaryAssetWriter(Magic, FormatVersion) { Uid = uid };
        writer.AddMeta(metaStream.ToArray());
        writer.AddBlock(BinaryAsset.Fourcc("DATA"), dataStream.ToArray(), BlockCodec.Zstd);
        return writer.ToArray();
    }

    /// <summary>Reads and validates a <c>.wanim</c> file from <paramref name="bytes"/>.</summary>
    public static AnimationClipData Read(ReadOnlyMemory<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        BinaryAsset asset;
        try
        {
            asset = BinaryAsset.Read(bytes, origin, Magic);
            if (asset.FormatVersion != FormatVersion)
            {
                throw new ContentException($"{origin}: unsupported .wanim version {asset.FormatVersion}.");
            }
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        byte[] metaBytes = asset.ReadBlock(BinaryAsset.MetaKind).ToArray();
        ReadOnlyMemory<byte> dataMem = asset.ReadBlock(BinaryAsset.Fourcc("DATA"));
        if (dataMem.Length % sizeof(float) != 0)
        {
            throw new ContentException($"{origin}: DATA block size {dataMem.Length} is not a multiple of 4.");
        }

        int totalFloats = dataMem.Length / sizeof(float);
        if (totalFloats > MaxTotalFloats)
        {
            throw new ContentException($"{origin}: DATA block has {totalFloats} floats, exceeding {MaxTotalFloats}.");
        }

        ReadOnlySpan<float> allFloats = MemoryMarshal.Cast<byte, float>(dataMem.Span);
        using var metaStream = new MemoryStream(metaBytes, writable: false);
        using var meta = new BinaryReader(metaStream, Encoding.UTF8);

        string clipName = ReadString(meta, origin);
        float duration = meta.ReadSingle();
        if (!float.IsFinite(duration) || duration < 0f)
        {
            throw new ContentException($"{origin}: invalid clip duration {duration}.");
        }

        int channelCount = meta.ReadInt32();
        if (channelCount < 0 || channelCount > MaxChannels)
        {
            throw new ContentException($"{origin}: invalid channel count {channelCount}.");
        }

        var channels = new AnimationChannelData[channelCount];
        for (int i = 0; i < channelCount; i++)
        {
            int targetIndex = meta.ReadInt32();
            string targetName = ReadString(meta, origin);
            byte rawPath = meta.ReadByte();
            byte rawInterp = meta.ReadByte();
            if (rawPath > (byte)AnimationTargetPath.Weights)
            {
                throw new ContentException($"{origin}: invalid target path {rawPath} on channel {i}.");
            }

            if (rawInterp > (byte)AnimationInterpolation.CubicSpline)
            {
                throw new ContentException($"{origin}: invalid interpolation {rawInterp} on channel {i}.");
            }

            var path = (AnimationTargetPath)rawPath;
            var interp = (AnimationInterpolation)rawInterp;
            int components = meta.ReadInt32();
            int keyCount = meta.ReadInt32();
            int valueCount = meta.ReadInt32();
            int floatOffset = meta.ReadInt32();

            if (components <= 0 || components > 4096)
            {
                throw new ContentException($"{origin}: invalid component count {components} on channel {i}.");
            }

            if (keyCount < 0 || keyCount > MaxKeyframesPerChannel)
            {
                throw new ContentException($"{origin}: invalid keyframe count {keyCount} on channel {i}.");
            }

            long expectedValues = (long)keyCount * components * (interp == AnimationInterpolation.CubicSpline ? 3L : 1L);
            if (valueCount != expectedValues)
            {
                throw new ContentException($"{origin}: channel {i} value count {valueCount} does not match expected {expectedValues}.");
            }

            if (floatOffset < 0 || (long)floatOffset + keyCount + valueCount > totalFloats)
            {
                throw new ContentException($"{origin}: channel {i} data range exceeds DATA block.");
            }

            float[] times = allFloats.Slice(floatOffset, keyCount).ToArray();
            float prev = float.NegativeInfinity;
            for (int k = 0; k < times.Length; k++)
            {
                if (!float.IsFinite(times[k]) || times[k] < prev)
                {
                    throw new ContentException($"{origin}: channel {i} timestamps are not monotonically non-decreasing finite numbers.");
                }

                prev = times[k];
            }

            float[] values = allFloats.Slice(floatOffset + keyCount, valueCount).ToArray();
            channels[i] = new AnimationChannelData(targetIndex, targetName, path, interp, times, values, components);
        }

        return new AnimationClipData(clipName, duration, channels);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value ?? "");
        if (utf8.Length > MaxNameLength)
        {
            Array.Resize(ref utf8, MaxNameLength);
        }

        writer.Write((ushort)utf8.Length);
        writer.Write(utf8);
    }

    private static string ReadString(BinaryReader reader, string origin)
    {
        ushort len = reader.ReadUInt16();
        if (len > MaxNameLength)
        {
            throw new ContentException($"{origin}: string length {len} exceeds {MaxNameLength}.");
        }

        byte[] bytes = reader.ReadBytes(len);
        if (bytes.Length != len)
        {
            throw new ContentException($"{origin}: unexpected end of META block.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static void WriteFloats(Stream stream, float[] values)
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(values.AsSpan());
        stream.Write(bytes);
    }
}
