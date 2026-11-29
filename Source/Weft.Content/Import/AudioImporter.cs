using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.Formats;
using Weft.Core.Logging;
using Weft.Interop;
using DecodeApi = Weft.Native.AudioDecode.AudioDecode;

namespace Weft.Content.Import;

/// <summary>
/// Sounds (WAV, FLAC, MP3, Ogg Vorbis) into <see cref="WsndFile"/>s: the sound is decoded once, here, to measure it (its length, its integrated loudness and its peak), and the file keeps the source as it is
/// or, with <c>preload="pcm"</c>, the decoded samples as 16-bit PCM. A loop is the one the sidecar gives (<c>loopStart</c>, <c>loopEnd</c>, in frames) or else the one the sound file declares itself
/// (<see cref="SoundLoopTags"/>). The decoders are the ones the audio library plays with, so what is measured is what is heard.
/// </summary>
public sealed class AudioImporter : IAssetImporter
{
    private const int ChunkFrames = 4096;

    /// <inheritdoc/>
    public string Name => "sound";

    /// <inheritdoc/>
    public IReadOnlyList<string> Extensions { get; } = AssetFormats.ExtensionsOfType("sound");

    /// <inheritdoc/>
    public string Fingerprint => "1; wsnd " + WsndFile.FormatVersion.ToString(CultureInfo.InvariantCulture) + "; ITU-R BS.1770-4 integrated loudness; pcm16 = round(sample * 32768)";

    /// <inheritdoc/>
    public ImportResult? Import(ImportContext context)
    {
        ImportSettings settings = context.Settings;
        string source = context.Source;
        if (settings.Preload == SoundPreload.Pcm && settings.Stream)
        {
            throw new ContentException($"'{source}': preload=\"pcm\" and stream=\"true\" cannot go together: samples are not decoded as they play.");
        }

        byte[] bytes = context.Bytes;
        if (bytes.Length is 0 || bytes.Length > BinaryAsset.MaxBlockBytes)
        {
            throw new ContentException($"'{source}' is {bytes.Length} bytes; a sound is 1 to {BinaryAsset.MaxBlockBytes}.");
        }

        if (!NativeLibraries.TryLoad(typeof(DecodeApi).Assembly, "audio_decode", out _))
        {
            throw new ContentException($"'{source}' cannot be imported: the sound decoders (the 'audio_decode' library) are not installed.");
        }

        using var pinned = new PinnedBytes(bytes);
        using SoundDecoder decoder = SoundDecoder.Open(pinned) ?? throw new ContentException($"'{source}' is not a WAV, FLAC, MP3 or Ogg Vorbis file this engine can read.");
        int rate = decoder.SampleRate;
        int channels = decoder.Channels;
        if (rate is < WsndInfo.MinSampleRate or > WsndInfo.MaxSampleRate)
        {
            throw new ContentException($"'{source}' has the sample rate {rate} Hz; a sound has {WsndInfo.MinSampleRate} to {WsndInfo.MaxSampleRate}.");
        }

        bool pcm = settings.Preload == SoundPreload.Pcm;
        var meter = new LoudnessMeter(channels, rate);
        float[] chunk = new float[ChunkFrames * channels];
        byte[] samples = pcm ? new byte[(int)Math.Clamp(decoder.Frames, ChunkFrames, 1 << 22) * channels * sizeof(short)] : [];
        long frames = 0;
        while (true)
        {
            int got = decoder.Read(chunk, ChunkFrames);
            if (got <= 0)
            {
                break;
            }

            frames += got;
            if (frames > WsndInfo.MaxFrames)
            {
                throw new ContentException($"'{source}' is longer than the {WsndInfo.MaxFrames} frames (about {WsndInfo.MaxFrames / rate / 60} minutes at its rate) a sound may have.");
            }

            meter.Add(chunk, got);
            if (pcm)
            {
                AppendPcm(ref samples, (frames - got) * channels * sizeof(short), chunk, got * channels);
            }
        }

        if (frames == 0)
        {
            throw new ContentException($"'{source}' has no sound in it.");
        }

        (int loopStart, int loopEnd) = Loop(source, settings, bytes, (int)frames);
        var info = new WsndInfo
        {
            SampleRate = rate,
            Frames = (int)frames,
            Channels = channels,
            Payload = pcm ? WsndPayload.Pcm16 : WsndPayload.Source,
            Flags = (settings.Stream ? WsndTraits.Stream : WsndTraits.None) | (loopEnd > 0 ? WsndTraits.Loops : WsndTraits.None),
            LoopStart = loopStart,
            LoopEnd = loopEnd,
            LoudnessLufs = meter.Loudness,
            Peak = meter.Peak,
        };
        return new ImportResult(WsndFile.Write(info, pcm ? samples.AsMemory(0, (int)info.PcmBytes) : bytes), AssetFormats.Sound.Extension);
    }

    /// <summary>The loop of the sound in frames (start and end, 0 and 0 for none): the sidecar's, or else the one the file declares.</summary>
    private static (int Start, int End) Loop(string source, ImportSettings settings, byte[] file, int frames)
    {
        if (settings.LoopStart is not null || settings.LoopEnd is not null)
        {
            long start = settings.LoopStart ?? 0;
            long end = settings.LoopEnd ?? frames;
            if (start >= end || end > frames)
            {
                throw new ContentException($"'{source}': the loop {start} to {end} is not inside the {frames} frames of the sound (loopStart is before loopEnd, which is not after its length).");
            }

            return ((int)start, (int)end);
        }

        if (SoundLoopTags.TryRead(file, out long declaredStart, out long declaredEnd))
        {
            long end = declaredEnd < 0 ? frames : declaredEnd;
            if (declaredStart >= 0 && declaredStart < end && end <= frames)
            {
                return ((int)declaredStart, (int)end);
            }

            Log.Warn("Content", $"{source}: the loop the file declares ({declaredStart} to {declaredEnd}) is not inside its {frames} frames and is left out.");
        }

        return (0, 0);
    }

    /// <summary>Appends <paramref name="count"/> samples as 16-bit PCM at byte <paramref name="at"/> of <paramref name="target"/>, which grows as needed.</summary>
    private static void AppendPcm(ref byte[] target, long at, float[] samples, int count)
    {
        long needed = at + ((long)count * sizeof(short));
        if (needed > target.Length)
        {
            Array.Resize(ref target, (int)Math.Min(Math.Max(needed, target.Length * 2L), BinaryAsset.MaxBlockBytes));
        }

        for (int i = 0; i < count; i++)
        {
            short value = (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(target.AsSpan((int)(at + (i * sizeof(short)))), value);
        }
    }
}
