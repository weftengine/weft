using System;
using System.Buffers.Binary;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.Formats;
using Weft.Content.Import;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>
/// The <c>.wsnd</c> sound container, with no native library: the layout, the limits against hostile files, the dump, the loudness measure, the loop tags and the sidecar's sound options.
/// </summary>
public class WsndFileTests
{
    private static readonly AssetUid s_uid = new(0x1234_5678_9ABC);

    private static WsndInfo Info(WsndPayload payload = WsndPayload.Source, int frames = 100, int channels = 2, WsndTraits flags = WsndTraits.None, int loopStart = 0, int loopEnd = 0) => new()
    {
        SampleRate = 44100,
        Frames = frames,
        Channels = channels,
        Payload = payload,
        Flags = flags,
        LoopStart = loopStart,
        LoopEnd = loopEnd,
        LoudnessLufs = -17.5f,
        Peak = 0.75f,
    };

    private static byte[] Bytes(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static byte[] Pcm(WsndInfo info, int seed) => Bytes((int)info.PcmBytes, seed);

    // ---- The layout -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASoundComesBackAsItWasWritten()
    {
        WsndInfo info = Info(flags: WsndTraits.Stream | WsndTraits.Loops, loopStart: 10, loopEnd: 90);
        byte[] source = Bytes(777, 1);
        byte[] file = WsndFile.Write(info, source, new WsndWriteOptions { Uid = s_uid, ImportHash = Bytes(32, 2) });

        WsndFile back = WsndFile.Read(file, "door.ogg.wsnd");

        Assert.True(WsndFile.IsWsnd(file));
        Assert.Equal(info, back.Info);
        Assert.Equal(s_uid, back.Uid);
        Assert.Equal(source, back.ReadPayload().ToArray());
        Assert.Equal(WsndFile.Magic, back.Container.Magic);
        Assert.Equal(2, back.Container.Blocks.Count);
        Assert.Equal((long)WsndFile.MetaSize, back.Container.Blocks[0].RawSize);
        Assert.Equal((uint)info.Flags, back.Container.Flags);
        Assert.Equal(Bytes(32, 2)[..16], back.Container.ImportHash.ToArray());
        Assert.Equal(0L, back.Container.Blocks[1].Offset % 4096); // the payload is page aligned, so that a streamer can map it
    }

    [Fact]
    public void SamplesComeBackAsTheyWere()
    {
        WsndInfo info = Info(WsndPayload.Pcm16, frames: 333, channels: 2);
        byte[] samples = Pcm(info, 3);

        WsndFile back = WsndFile.Read(WsndFile.Write(info, samples));

        Assert.Equal(info, back.Info);
        Assert.Equal(samples, back.ReadPayload().ToArray());
        Assert.Equal(333L * 2 * 2, info.PcmBytes);
    }

    [Fact]
    public void TheSameSoundMakesTheSameBytes()
    {
        WsndInfo info = Info(flags: WsndTraits.Loops, loopStart: 1, loopEnd: 2);
        byte[] source = Bytes(300, 4);

        Assert.Equal(WsndFile.Write(info, source), WsndFile.Write(info, source));
        Assert.NotEqual(WsndFile.Write(info, source), WsndFile.Write(info with { LoudnessLufs = -17.4f }, source));
    }

    [Fact]
    public void ADescriptionThatCannotBeAFileIsRefusedByTheWriter()
    {
        byte[] source = Bytes(10, 1);
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(frames: 0), source));
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(channels: 3), source));
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(flags: WsndTraits.Loops), source));                                     // a loop flag with no loop
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(flags: WsndTraits.Loops, loopStart: 5, loopEnd: 101), source));       // past the end
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(loopStart: 5, loopEnd: 6), source));                                   // a loop with no flag
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(WsndPayload.Pcm16, flags: WsndTraits.Stream), Pcm(Info(), 1)));         // samples do not stream
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(WsndPayload.Pcm16), new byte[5]));                                      // not the size of the samples
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info(), ReadOnlyMemory<byte>.Empty));
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info() with { LoudnessLufs = float.NaN }, source));
        Assert.Throws<ArgumentException>(() => WsndFile.Write(Info() with { SampleRate = 999 }, source));
    }

    [Fact]
    public void TheTableKnowsTheFormat()
    {
        Assert.Same(AssetFormats.Sound, AssetFormats.Find("res://imported/sounds/door.ogg.wsnd"));
        Assert.Equal((".wsnd", AssetFormKind.Imported, WsndFile.Magic), (AssetFormats.Sound.Extension, AssetFormats.Sound.Kind, AssetFormats.Sound.Magic));
        Assert.Equal(WsndFile.FormatVersion, AssetFormats.Sound.Version);
        Assert.Same(AssetFormats.Sound, AssetFormats.FindMagic(WsndFile.Write(Info(), Bytes(5, 1))));
        Assert.Equal([".wav", ".ogg", ".flac", ".mp3"], AssetFormats.ExtensionsOfType("sound"));
        Assert.Equal([".wav", ".ogg", ".flac", ".mp3"], new AudioImporter().Extensions);
        Assert.True(AssetDumpers.IsRegistered(WsndFile.Magic));
    }

    // ---- Hostile files --------------------------------------------------------------------------------------------------------------

    private static byte[] Meta(int rate = 44100, int frames = 100, int loopStart = 0, int loopEnd = 0, float loudness = -17.5f, float peak = 0.5f, uint flags = 0, byte channels = 2, byte payload = 0, ulong reserved = 0, int size = WsndFile.MetaSize)
    {
        byte[] meta = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(meta, rate);
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(4), frames);
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(8), loopStart);
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(12), loopEnd);
        BinaryPrimitives.WriteSingleLittleEndian(meta.AsSpan(16), loudness);
        BinaryPrimitives.WriteSingleLittleEndian(meta.AsSpan(20), peak);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(24), flags);
        meta[28] = channels;
        meta[29] = payload;
        if (size >= WsndFile.MetaSize)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(meta.AsSpan(32), reserved);
        }

        return meta;
    }

    private static byte[] Make(byte[] meta, byte[]? data, uint headerFlags = 0, BlockCodec codec = BlockCodec.None, uint dataKind = 0x41544144, uint magic = 0x444E5357, int version = 1, bool extraBlock = false)
    {
        var writer = new BinaryAssetWriter(magic, version) { Flags = headerFlags };
        writer.AddMeta(meta);
        if (data is not null)
        {
            writer.AddBlock(dataKind, data, codec);
        }

        if (extraBlock)
        {
            writer.AddBlock(BinaryAsset.Fourcc("EXTR"), new byte[4]);
        }

        return writer.ToArray();
    }

    [Fact]
    public void AValidHandMadeFileReads()
    {
        // The helper makes what the writer makes, so that the refusals below are about one number each.
        byte[] file = Make(Meta(peak: 0.75f), Bytes(20, 1));
        Assert.Equal(WsndFile.Write(Info(frames: 100), Bytes(20, 1)), file);
        Assert.Equal(100, WsndFile.Read(file).Info.Frames);
    }

    [Theory]
    [InlineData("rate0", 0, 100, 0, 0, 0u, 2, 0, "sample rate")]
    [InlineData("rate-1", -1, 100, 0, 0, 0u, 2, 0, "sample rate")]
    [InlineData("rate high", 400000, 100, 0, 0, 0u, 2, 0, "sample rate")]
    [InlineData("no frames", 44100, 0, 0, 0, 0u, 2, 0, "frames")]
    [InlineData("negative frames", 44100, -5, 0, 0, 0u, 2, 0, "frames")]
    [InlineData("too many frames", 44100, (1 << 28) + 1, 0, 0, 0u, 2, 0, "frames")]
    [InlineData("no channels", 44100, 100, 0, 0, 0u, 0, 0, "channels")]
    [InlineData("three channels", 44100, 100, 0, 0, 0u, 3, 0, "channels")]
    [InlineData("payload 2", 44100, 100, 0, 0, 0u, 2, 2, "payload")]
    [InlineData("unknown flag", 44100, 100, 0, 0, 8u, 2, 0, "flags this engine does not know")]
    [InlineData("loop flag without a loop", 44100, 100, 0, 0, 2u, 2, 0, "loop")]
    [InlineData("loop start after end", 44100, 100, 50, 40, 2u, 2, 0, "loop")]
    [InlineData("empty loop", 44100, 100, 50, 50, 2u, 2, 0, "loop")]
    [InlineData("loop past the end", 44100, 100, 10, 101, 2u, 2, 0, "loop")]
    [InlineData("loop with no flag", 44100, 100, 10, 20, 0u, 2, 0, "not flagged as looping")]
    [InlineData("streaming samples", 44100, 100, 0, 0, 1u, 2, 1, "stream")]
    public void ANumberOutsideItsLimitsIsRefused(string name, int rate, int frames, int loopStart, int loopEnd, uint flags, int channels, int payload, string fragment)
    {
        byte[] data = payload == 1 ? new byte[Math.Max(0, Math.Min(frames, 1000)) * Math.Max(channels, 1) * 2] : Bytes(20, 1);
        byte[] file = Make(Meta(rate, frames, loopStart, loopEnd, flags: flags, channels: (byte)channels, payload: (byte)payload), data, flags);

        ContentException error = Assert.Throws<ContentException>(() => WsndFile.Read(file, name));
        Assert.Contains(fragment, error.Message, StringComparison.Ordinal);
        Assert.Contains(name, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOtherWaysAFileIsNotASound()
    {
        byte[] data = Bytes(20, 1);
        Assert.Contains("loudness", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(loudness: float.NaN), data))).Message, StringComparison.Ordinal);
        Assert.Contains("loudness", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(loudness: 100f), data))).Message, StringComparison.Ordinal);
        Assert.Contains("loudness", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(loudness: -500f), data))).Message, StringComparison.Ordinal);
        Assert.Contains("peak", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(peak: -1f), data))).Message, StringComparison.Ordinal);
        Assert.Contains("peak", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(peak: float.PositiveInfinity), data))).Message, StringComparison.Ordinal);
        Assert.Contains("reserved", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(reserved: 1), data))).Message, StringComparison.Ordinal);
        Assert.Contains("META of 41", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(size: 41), data))).Message, StringComparison.Ordinal);
        Assert.Contains("META of 39", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(size: 39), data))).Message, StringComparison.Ordinal);
        Assert.Contains("flags in its header", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, headerFlags: 1))).Message, StringComparison.Ordinal);
        Assert.Contains("2 (META and DATA)", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), null))).Message, StringComparison.Ordinal);
        Assert.Contains("2 (META and DATA)", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, extraBlock: true))).Message, StringComparison.Ordinal);
        Assert.Contains("where 'DATA' belongs", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, dataKind: BinaryAsset.Fourcc("SAMP")))).Message, StringComparison.Ordinal);
        Assert.Contains("compressed", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, codec: BlockCodec.Zstd))).Message, StringComparison.Ordinal);
        Assert.Contains("empty DATA", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), []))).Message, StringComparison.Ordinal);
        Assert.Contains("not a 'WSND' one", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, magic: BinaryAsset.Fourcc("WTEX")))).Message, StringComparison.Ordinal);
        Assert.Contains("version 2", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(), data, version: 2))).Message, StringComparison.Ordinal);
        Assert.Contains("frames of 2 channels are 400", Assert.Throws<ContentException>(() => WsndFile.Read(Make(Meta(payload: 1), new byte[399]))).Message, StringComparison.Ordinal);
        Assert.Throws<ContentException>(() => WsndFile.Read(new byte[10]));
        Assert.Throws<ContentException>(() => WsndFile.Read(Array.Empty<byte>()));
        Assert.False(WsndFile.IsWsnd(new byte[100]));
    }

    [Fact]
    public void ADamagedPayloadIsFoundWhenItIsRead()
    {
        byte[] file = WsndFile.Write(Info(), Bytes(100, 1));
        WsndFile ok = WsndFile.Read(file);
        file[(int)ok.Container.Blocks[1].Offset + 3] ^= 0xFF;

        WsndFile damaged = WsndFile.Read(file); // the table and META are fine
        Assert.Contains("checksum", Assert.Throws<ContentException>(() => damaged.ReadPayload()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FuzzingAValidFileOnlyEverGivesAContentException()
    {
        WsndInfo looping = Info(flags: WsndTraits.Loops | WsndTraits.Stream, loopStart: 3, loopEnd: 90);
        WsndInfo samples = Info(WsndPayload.Pcm16, frames: 150, channels: 2, flags: WsndTraits.Loops, loopStart: 0, loopEnd: 150);
        byte[][] valid = [WsndFile.Write(looping, Bytes(900, 1), new WsndWriteOptions { Uid = s_uid }), WsndFile.Write(samples, Pcm(samples, 2), new WsndWriteOptions { Uid = s_uid })];
        int tolerated = 0;
        for (int seed = 0; seed < 300; seed++)
        {
            byte[] original = valid[seed % 2];
            int tableEnd = BinaryAsset.HeaderSize + (2 * BinaryAsset.BlockRowSize);
            int metaStart = (int)BinaryAsset.Read(original).Blocks[0].Offset;
            var random = new System.Random(seed);
            byte[] file = (byte[])original.Clone();
            int edits = 1 + random.Next(4);
            for (int edit = 0; edit < edits; edit++)
            {
                // Most edits land where the numbers are: the header, the table and META.
                int at = random.Next(3) switch
                {
                    0 => random.Next(tableEnd),
                    1 => metaStart + random.Next(WsndFile.MetaSize),
                    _ => random.Next(file.Length),
                };
                at = Math.Min(at, file.Length - 1);
                switch (random.Next(5))
                {
                    case 0:
                        file[at] ^= (byte)(1 << random.Next(8));
                        break;
                    case 1:
                        file[at] = (byte)random.Next(256);
                        break;
                    case 2 when at + 4 <= file.Length:
                        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), new[] { 0u, uint.MaxValue, 1u << 31, 1u << 28, (1u << 28) + 1, 2u, 3u, 999u, 400000u }[random.Next(9)]);
                        break;
                    case 3 when at + 8 <= file.Length:
                        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at), new[] { 0UL, ulong.MaxValue, 1UL << 32, (ulong)file.Length }[random.Next(4)]);
                        break;
                    default:
                        file = file[..Math.Max(1, at)];
                        break;
                }
            }

            if (seed % 2 == 0)
            {
                SealContainer(file); // so that the numbers are judged and not the checksum of the table
            }

            if (seed % 4 < 2 && file.Length >= metaStart + WsndFile.MetaSize)
            {
                SealMeta(file, metaStart); // and so that META is judged and not its checksum
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                WsndFile sound = WsndFile.Read(file, "fuzz");
                try
                {
                    _ = sound.ReadPayload();
                }
                catch (ContentException)
                {
                    // refused, which is the point
                }

                Assert.Null(sound.Info.Check());
                AssetDumpers.Dump(file, "fuzz", new StringWriter());
                tolerated++;
            }
            catch (ContentException)
            {
                // refused
            }

            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16 * 1024 * 1024, $"seed {seed} allocated a lot");
        }

        Assert.InRange(tolerated, 1, 299); // some edits (a flipped payload byte, a changed peak) leave a file that reads
    }

    private static void SealContainer(byte[] file)
    {
        if (file.Length < 64)
        {
            return;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(16));
        if (count is >= 1 and <= 4096 && BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(24)) == 64 && 64 + (count * 40L) <= file.Length)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(56), BinaryAsset.HeaderChecksum(file.AsSpan(0, 64), file.AsSpan(64, (int)count * 40)));
        }
    }

    private static void SealMeta(byte[] file, int metaStart)
    {
        if (BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(64 + 8)) == (ulong)metaStart && BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(64 + 16)) == WsndFile.MetaSize)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(64 + 32), Crc32C.Compute(file.AsSpan(metaStart, WsndFile.MetaSize)));
            SealContainer(file);
        }
    }

    // ---- The dump -------------------------------------------------------------------------------------------------------------------

    private static string Dump(byte[] file)
    {
        var text = new StringWriter();
        AssetDumpers.Dump(file, "door.ogg.wsnd", text);
        return text.ToString();
    }

    [Fact]
    public void TheDumpListsTheMeta()
    {
        WsndInfo info = Info(flags: WsndTraits.Loops | WsndTraits.Stream, loopStart: 441, loopEnd: 44100, frames: 88200, channels: 1) with { LoudnessLufs = -23.04f, Peak = 0.5f };
        string dump = Dump(WsndFile.Write(info, Bytes(64, 1), new WsndWriteOptions { Uid = s_uid }));

        Assert.Contains("WSND (Imported sound), version 1", dump, StringComparison.Ordinal);
        Assert.Contains(s_uid.ToString(), dump, StringComparison.Ordinal);
        foreach (string line in new[]
        {
            "sample_rate = 44100", "channels = 1", "frames = 88200", "seconds = 2.000", "loop = 441 to 44100", "loudness = -23.0 LUFS", "peak = 0.5000", "stream = yes", "payload = source file", "flags = Stream | Loops",
        })
        {
            Assert.Contains(line, dump, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("failed", dump, StringComparison.Ordinal);
        string pcm = Dump(WsndFile.Write(Info(WsndPayload.Pcm16, frames: 10, channels: 2), new byte[40]));
        Assert.Contains("loop = none", pcm, StringComparison.Ordinal);
        Assert.Contains("payload = pcm16 samples", pcm, StringComparison.Ordinal);
        Assert.Contains("stream = no", pcm, StringComparison.Ordinal);
        Assert.Contains("flags = none", pcm, StringComparison.Ordinal);
        Assert.Contains("invalid = ", Dump(Make(Meta(rate: 5), Bytes(8, 1))), StringComparison.Ordinal); // a damaged META is said, not thrown
    }

    // ---- The loudness measure -------------------------------------------------------------------------------------------------------

    private static float[] Sine(int rate, int channels, double seconds, double hertz, double amplitude, double start = 0)
    {
        int frames = (int)(seconds * rate);
        float[] samples = new float[frames * channels];
        for (int f = 0; f < frames; f++)
        {
            for (int c = 0; c < channels; c++)
            {
                samples[(f * channels) + c] = (float)(Math.Sin(2 * Math.PI * hertz * (f + (start * rate)) / rate) * amplitude);
            }
        }

        return samples;
    }

    private static LoudnessMeter Measure(int rate, int channels, params float[][] pieces)
    {
        var meter = new LoudnessMeter(channels, rate);
        foreach (float[] piece in pieces)
        {
            meter.Add(piece, piece.Length / channels);
        }

        return meter;
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(22050)]
    [InlineData(96000)]
    public void AStereoSineReadsItsPeakLevelInLufsAsEbuTech3341Says(int rate)
    {
        // A 997 Hz sine at -20 dB (a peak of 0.1) in both channels reads -20 LUFS: the K weighting has a gain of 0.691 dB at 997 Hz, which the offset of the measure takes out again.
        LoudnessMeter meter = Measure(rate, 2, Sine(rate, 2, 6, 997, 0.1));

        Assert.Equal(-20f, meter.Loudness, 0.1f);
        Assert.Equal(0.1f, meter.Peak, 1e-3f);
        Assert.Equal(6L * rate, meter.Frames);
    }

    [Fact]
    public void AMonoSineIsThreeDecibelsQuieterThanTheSameInBothChannels()
    {
        float stereo = Measure(48000, 2, Sine(48000, 2, 5, 997, 0.25)).Loudness;
        float mono = Measure(48000, 1, Sine(48000, 1, 5, 997, 0.25)).Loudness;

        Assert.Equal(stereo - 3.01f, mono, 0.05f);
    }

    [Fact]
    public void TheMeasureDoesNotDependOnHowTheSamplesAreFedInPieces()
    {
        float[] whole = Sine(48000, 2, 3, 440, 0.3);
        LoudnessMeter one = Measure(48000, 2, whole);
        LoudnessMeter pieces = Measure(48000, 2, whole[..2000], whole[2000..99998], whole[99998..]);

        Assert.Equal(one.Loudness, pieces.Loudness);
        Assert.Equal(one.Peak, pieces.Peak);
    }

    [Fact]
    public void SilenceAndNothingAreTheLowestLoudness()
    {
        Assert.Equal(WsndInfo.MinLoudness, Measure(48000, 2, new float[2 * 48000 * 3]).Loudness);
        Assert.Equal(WsndInfo.MinLoudness, new LoudnessMeter(2, 48000).Loudness);
        Assert.Equal(WsndInfo.MinLoudness, Measure(48000, 1, Sine(48000, 1, 2, 997, 0.00001)).Loudness); // under the absolute gate of -70 LUFS
    }

    [Fact]
    public void ThePartsMuchQuieterThanTheRestAreGatedOut()
    {
        // Six loud seconds and six seconds 40 dB quieter (above the absolute gate, far under the relative one): the quiet part does not count. The blocks that straddle the change are in: -0.1 dB.
        float[] loud = Sine(48000, 2, 6, 997, 0.1);
        float[] quiet = Sine(48000, 2, 6, 997, 0.001, start: 6);

        float gated = Measure(48000, 2, loud, quiet).Loudness;

        Assert.Equal(-20f, gated, 0.25f);
        Assert.True(gated > -22f); // taken whole, the sound would be 3 LU quieter
    }

    [Fact]
    public void ASoundShorterThanABlockIsMeasuredAsOneBlock()
    {
        float lufs = Measure(48000, 2, Sine(48000, 2, 0.25, 997, 0.1)).Loudness; // 250 ms: 2 hops of 100 ms and a part of a third

        Assert.InRange(lufs, -23f, -17f);
        Assert.Equal(lufs, Measure(48000, 2, Sine(48000, 2, 0.25, 997, 0.1)).Loudness); // and always the same
    }

    [Fact]
    public void ALoudSoundIsCappedAtTheHighestLoudnessAWsndMayState()
    {
        float[] clipped = Sine(48000, 2, 3, 997, 1000);

        Assert.True(Measure(48000, 2, clipped).Loudness <= WsndInfo.MaxLoudness);
    }

    [Fact]
    public void AnOddRateStillMeasures()
    {
        // Below 8 kHz the corners of the filters are moved under the Nyquist frequency: the result is a number, not a blown-up filter.
        float lufs = Measure(2000, 1, Sine(2000, 1, 4, 100, 0.5)).Loudness;

        Assert.InRange(lufs, WsndInfo.MinLoudness, WsndInfo.MaxLoudness);
        Assert.Equal(WsndInfo.MinLoudness, Measure(1000, 1, new float[4000]).Loudness);
        Assert.InRange(Measure(11025, 1, Sine(11025, 1, 3, 440, 0.2)).Loudness, -40f, -5f);
    }

    // ---- Loop points the file declares ----------------------------------------------------------------------------------------------

    [Fact]
    public void AWavSmplChunkGivesTheLoopWithItsEndOneFrameLater()
    {
        byte[] wav = SoundBytes.Sine(8000, 1, 1, 440, 0.5, loop: (1000, 3999)); // WAV says the last frame of the loop; the format here says the frame after it

        Assert.True(SoundLoopTags.TryRead(wav, out long start, out long end));
        Assert.Equal((1000L, 4000L), (start, end));
        Assert.False(SoundLoopTags.TryRead(SoundBytes.Sine(8000, 1, 1, 440, 0.5), out _, out _));
    }

    [Fact]
    public void AnOggOrFlacCommentGivesTheLoop()
    {
        Assert.True(SoundLoopTags.TryRead(SoundBytes.OggHead("TITLE=door", "LOOPSTART=1000", "LOOPLENGTH=500"), out long start, out long end));
        Assert.Equal((1000L, 1500L), (start, end));
        Assert.True(SoundLoopTags.TryRead(SoundBytes.OggHead("loopstart=10", "loopend=70"), out start, out end));
        Assert.Equal((10L, 70L), (start, end));
        Assert.True(SoundLoopTags.TryRead(SoundBytes.OggHead("LOOP_START=5"), out start, out end));
        Assert.Equal((5L, -1L), (start, end)); // no end: the loop runs to the end of the sound
        Assert.False(SoundLoopTags.TryRead(SoundBytes.OggHead("TITLE=door", "LOOPSTART=abc", "LOOPEND=-4"), out _, out _));
        Assert.False(SoundLoopTags.TryRead(SoundBytes.OggHead("ARTIST=nobody"), out _, out _));

        // A comment packet that is bigger than a page's lacing (255 bytes a segment) still reads.
        Assert.True(SoundLoopTags.TryRead(SoundBytes.OggHead("COMMENT=" + new string('x', 3000), "LOOPSTART=7", "LOOPEND=9"), out start, out end));
        Assert.Equal((7L, 9L), (start, end));

        byte[] flac = [.. "fLaC"u8, 0x80, 0, 0, 34, .. new byte[34]];
        Assert.False(SoundLoopTags.TryRead(flac, out _, out _));
        byte[] tagged = SoundBytes.FlacWithTags(flac, "LOOPSTART=100", "LOOPLENGTH=900");
        Assert.True(SoundLoopTags.TryRead(tagged, out start, out end));
        Assert.Equal((100L, 1000L), (start, end));
    }

    [Fact]
    public void NoTruncationOrNoiseMakesTheTagReaderThrow()
    {
        byte[][] files =
        [
            SoundBytes.Sine(8000, 1, 0.2, 440, 0.5, loop: (10, 20)),
            SoundBytes.OggHead("LOOPSTART=1000", "LOOPLENGTH=500"),
            SoundBytes.FlacWithTags([.. "fLaC"u8, 0x80, 0, 0, 34, .. new byte[34]], "LOOPSTART=1", "LOOPEND=2"),
        ];
        foreach (byte[] file in files)
        {
            for (int length = 0; length <= file.Length; length++)
            {
                _ = SoundLoopTags.TryRead(file.AsSpan(0, length), out _, out _);
            }

            for (int seed = 0; seed < 200; seed++)
            {
                var random = new System.Random(seed);
                byte[] noisy = (byte[])file.Clone();
                for (int edit = 0; edit < 4; edit++)
                {
                    noisy[random.Next(noisy.Length)] = (byte)random.Next(256);
                }

                _ = SoundLoopTags.TryRead(noisy, out _, out _);
            }
        }

        // A comment block that claims four billion comments, and a vendor that is longer than the file.
        byte[] liar = [.. "OggS"u8, 0, 0, .. new byte[8], 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 30, 30, .. new byte[60]];
        Assert.False(SoundLoopTags.TryRead(liar, out _, out _));
        Assert.False(SoundLoopTags.TryRead([.. "fLaC"u8, 0x84, 0, 0, 12, 0xFF, 0xFF, 0xFF, 0x7F, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF], out _, out _));
        Assert.False(SoundLoopTags.TryRead("RIFFxxxxWAVEsmpl\xFF\xFF\xFF\xFF"u8.ToArray(), out _, out _));
        Assert.False(SoundLoopTags.TryRead([.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8, .. "LIST"u8, 0xFF, 0xFF, 0xFF, 0xFF, .. new byte[60]], out _, out _)); // a chunk of four gigabytes: the walk ends, it does not wrap round
        Assert.False(SoundLoopTags.TryRead([.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8, .. "smpl"u8, 36, 0, 0, 0, .. new byte[28], 0xFF, 0xFF, 0xFF, 0xFF, .. new byte[30]], out _, out _)); // four billion loops in a chunk that holds none
    }

    // ---- The sidecar's sound options ------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSidecarSaysHowASoundIsImported()
    {
        ImportSettings none = ImportSettings.Parse("<Import/>", "x.ogg.wimp");
        Assert.Equal((SoundPreload.Source, false, null, null), (none.Preload, none.Stream, none.LoopStart, none.LoopEnd));

        ImportSettings all = ImportSettings.Parse("<Import preload=\"pcm\" stream=\"false\" loopStart=\"100\" loopEnd=\"2000\"/>", "x.wav.wimp");
        Assert.Equal((SoundPreload.Pcm, false, 100L, 2000L), (all.Preload, all.Stream, all.LoopStart, all.LoopEnd));

        ImportSettings streams = ImportSettings.Parse("<Import version=\"2\" uid=\"uid://0000000000000\" stream=\"true\" loopStart=\"0\"/>", "x.ogg.wimp");
        Assert.Equal((SoundPreload.Source, true, 0L, (long?)null), (streams.Preload, streams.Stream, streams.LoopStart, streams.LoopEnd));

        Assert.Throws<ContentException>(() => ImportSettings.Parse("<Import preload=\"zip\"/>", "x.wimp"));
        Assert.Throws<ContentException>(() => ImportSettings.Parse("<Import loopStart=\"-1\"/>", "x.wimp"));
        Assert.Throws<ContentException>(() => ImportSettings.Parse("<Import loopEnd=\"1.5\"/>", "x.wimp"));
        Assert.Throws<ContentException>(() => ImportSettings.Parse("<Import stream=\"maybe\"/>", "x.wimp"));
    }

    [Fact]
    public void TheSoundOptionsArePartOfTheImportKeyAndTheImportersOwnWritesAreNot()
    {
        string written = "<Import uid=\"uid://abcdefghjkmnp\" version=\"2\" sourceHash=\"" + new string('a', 64) + "\" loopStart=\"100\"/>";
        string handEdited = "<Import loopStart=\"100\"/>";

        Assert.Equal(ImportSettings.KeyText(handEdited), ImportSettings.KeyText(written));
        Assert.NotEqual(ImportSettings.KeyText(handEdited), ImportSettings.KeyText("<Import loopStart=\"200\"/>"));
        Assert.NotEqual(ImportSettings.KeyText(handEdited), ImportSettings.KeyText("<Import loopStart=\"100\" preload=\"pcm\"/>"));
        Assert.Equal("", ImportSettings.KeyText("<Import uid=\"uid://abcdefghjkmnp\" version=\"2\"/>")); // a sidecar of only what the importer writes is none
    }
}
