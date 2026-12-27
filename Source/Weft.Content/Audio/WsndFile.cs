using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using Weft.Content.Formats;
using Weft.Core.Assets;

namespace Weft.Content.Audio;

/// <summary>What the <c>DATA</c> block of a <c>.wsnd</c> holds.</summary>
public enum WsndPayload : byte
{
    /// <summary>The bytes of the source file as they were (a WAV, FLAC, MP3 or Ogg Vorbis file): the sound is decoded when it is loaded, exactly as a source that was not imported is.</summary>
    Source = 0,

    /// <summary>The samples, 16-bit signed little-endian, interleaved (<c>frames x channels</c>): the sound is loaded without a decoder.</summary>
    Pcm16 = 1,
}

/// <summary>The bits of the flags of a <c>.wsnd</c> (in its header and in its <c>META</c>): what is true of the sound.</summary>
[Flags]
public enum WsndTraits : uint
{
    /// <summary>No flag.</summary>
    None = 0,

    /// <summary>The sound is meant to be decoded as it plays (music, long ambience) unless the caller says otherwise. Only a <see cref="WsndPayload.Source"/> payload can be.</summary>
    Stream = 1,

    /// <summary>The sound has loop points (<see cref="WsndInfo.LoopStart"/> and <see cref="WsndInfo.LoopEnd"/>).</summary>
    Loops = 2,
}

/// <summary>
/// What a <c>.wsnd</c> says about its sound: the shape, the loop points, the loudness and what the payload is (it is the <c>META</c>). The same record describes the sound to write and the sound that was read.
/// <see cref="Check"/> says whether it can be a file; the reader and the writer both go by it.
/// </summary>
public sealed record WsndInfo
{
    /// <summary>The lowest sample rate a sound may have, in hertz.</summary>
    public const int MinSampleRate = 1000;

    /// <summary>The highest sample rate a sound may have, in hertz.</summary>
    public const int MaxSampleRate = 384000;

    /// <summary>The most frames a sound may have (about 1 hour 41 minutes at 44.1 kHz): what a hostile file can make an importer or a loader decode.</summary>
    public const int MaxFrames = 1 << 28;

    /// <summary>The lowest loudness a file may state: silence is measured as this (LUFS).</summary>
    public const float MinLoudness = -120f;

    /// <summary>The highest loudness a file may state (LUFS).</summary>
    public const float MaxLoudness = 10f;

    /// <summary>The highest peak a file may state (a linear amplitude).</summary>
    public const float MaxPeak = 1e6f;

    /// <summary>How many frames a second the sound has.</summary>
    public required int SampleRate { get; init; }

    /// <summary>How many frames it has (a frame is one sample per channel): the length the engine plays, 1 to <see cref="MaxFrames"/>.</summary>
    public required int Frames { get; init; }

    /// <summary>1 or 2: a source with more channels is folded down to stereo (the way the engine plays it), and so is a <see cref="WsndPayload.Pcm16"/> payload.</summary>
    public required int Channels { get; init; }

    /// <summary>What the payload is.</summary>
    public WsndPayload Payload { get; init; }

    /// <summary>The flags; <see cref="WsndTraits.Loops"/> must agree with the loop points (see <see cref="Check"/>).</summary>
    public WsndTraits Flags { get; init; }

    /// <summary>With <see cref="WsndTraits.Loops"/>: the frame a loop goes back to. 0 otherwise.</summary>
    public int LoopStart { get; init; }

    /// <summary>With <see cref="WsndTraits.Loops"/>: the frame after the last one of the loop (the end is not played), more than <see cref="LoopStart"/> and at most <see cref="Frames"/>. 0 otherwise.</summary>
    public int LoopEnd { get; init; }

    /// <summary>The integrated loudness in LUFS (ITU-R BS.1770-4 with its gating), <see cref="MinLoudness"/> for silence: what a sound is balanced by.</summary>
    public float LoudnessLufs { get; init; } = MinLoudness;

    /// <summary>The highest absolute sample, as a linear amplitude (1 is full scale; above 1 is possible for a decoder's float output).</summary>
    public float Peak { get; init; }

    /// <summary>Whether <see cref="WsndTraits.Stream"/> is set.</summary>
    public bool Streams => (Flags & WsndTraits.Stream) != 0;

    /// <summary>Whether <see cref="WsndTraits.Loops"/> is set.</summary>
    public bool HasLoop => (Flags & WsndTraits.Loops) != 0;

    /// <summary>The length in seconds.</summary>
    public double Seconds => (double)Frames / SampleRate;

    /// <summary>The size in bytes a <see cref="WsndPayload.Pcm16"/> payload of this sound has.</summary>
    public long PcmBytes => (long)Frames * Channels * sizeof(short);

    /// <summary>The flags a reader of this version knows.</summary>
    internal const WsndTraits KnownFlags = WsndTraits.Stream | WsndTraits.Loops;

    /// <summary>Why this cannot be the description of a file, or null. Looks at the numbers only, so that nothing is allocated for a sound that cannot be.</summary>
    public string? Check()
    {
        if (SampleRate is < MinSampleRate or > MaxSampleRate)
        {
            return $"has the sample rate {SampleRate} Hz; it is {MinSampleRate} to {MaxSampleRate}";
        }

        if (Frames is < 1 or > MaxFrames)
        {
            return $"has {Frames} frames; it has 1 to {MaxFrames}";
        }

        if (Channels is not (1 or 2))
        {
            return $"has {Channels} channels; it has 1 or 2";
        }

        if (!Enum.IsDefined(Payload))
        {
            return $"has the payload {(byte)Payload}, which this engine does not know";
        }

        if ((Flags & ~KnownFlags) != 0)
        {
            return $"has flags this engine does not know (0x{(uint)Flags:x8})";
        }

        if (HasLoop)
        {
            if (LoopStart < 0 || LoopStart >= LoopEnd || LoopEnd > Frames)
            {
                return $"has the loop {LoopStart} to {LoopEnd}; a loop starts at 0 or later, ends after its start and not after the {Frames} frames";
            }
        }
        else if (LoopStart != 0 || LoopEnd != 0)
        {
            return "has loop points and is not flagged as looping";
        }

        if (Streams && Payload == WsndPayload.Pcm16)
        {
            return "is flagged to stream and holds samples, which are not decoded as they play";
        }

        if (!(LoudnessLufs >= MinLoudness && LoudnessLufs <= MaxLoudness))
        {
            return $"has a loudness that is not from {MinLoudness} to {MaxLoudness} LUFS";
        }

        if (!(Peak >= 0f && Peak <= MaxPeak))
        {
            return "has a peak that is not from 0 to a million";
        }

        return Payload == WsndPayload.Pcm16 && PcmBytes > BinaryAsset.MaxBlockBytes ? $"has {PcmBytes} bytes of samples; at most {BinaryAsset.MaxBlockBytes} are allowed" : null;
    }
}

/// <summary>How a <c>.wsnd</c> is written; what is not the sound itself.</summary>
public sealed record WsndWriteOptions
{
    /// <summary>The UID of the asset; none by default (the sidecar of the source holds it).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The import key's hash (16 bytes or the 32 of the SHA-256, of which the first 16 are kept); empty for none.</summary>
    public ReadOnlyMemory<byte> ImportHash { get; init; }
}

/// <summary>
/// A sound file on the common container (<c>.wsnd</c>, <see cref="BinaryAsset"/> with the magic <c>WSND</c>): a <c>META</c> block (<see cref="WsndInfo"/>) and a <c>DATA</c> block with the payload, stored as it is
/// (both blocks are never compressed: the payload is a compressed sound or samples). The layout and its limits are in <c>Docs/engine/content/binary-formats.md</c>.
/// </summary>
/// <remarks>
/// The file is untrusted. <see cref="Read(ReadOnlyMemory{byte}, string)"/> checks the container, then every number of <c>META</c> against the limits of <see cref="WsndInfo"/>, then that the blocks are exactly
/// <c>META</c> and <c>DATA</c> with the size the <c>META</c> implies; nothing is allocated for a size before it has passed. The payload is read (and its checksum checked) when it is asked for. Everything wrong is
/// a <see cref="ContentException"/>.
/// </remarks>
public sealed class WsndFile
{
    /// <summary>The magic of the format, <c>WSND</c>.</summary>
    public static readonly uint Magic = BinaryAsset.Fourcc("WSND");

    /// <summary>The version of the format that is written and read.</summary>
    public const int FormatVersion = 1;

    /// <summary>The size of <c>META</c> in version 1.</summary>
    public const int MetaSize = 40;

    /// <summary>The kind of the block that holds the payload.</summary>
    public static readonly uint DataKind = BinaryAsset.Fourcc("DATA");

    private readonly BinaryAsset _asset;

    private WsndFile(BinaryAsset asset, WsndInfo info)
    {
        _asset = asset;
        Info = info;
    }

    /// <summary>What the file says about the sound.</summary>
    public WsndInfo Info { get; }

    /// <summary>What the file is called in messages.</summary>
    public string Name => _asset.Name;

    /// <summary>The UID in the header.</summary>
    public AssetUid Uid => _asset.Uid;

    /// <summary>The container the file is on (for the block table).</summary>
    public BinaryAsset Container => _asset;

    /// <summary>Whether the first bytes of a file are the header of a sound (the magic and the sizes of a container; nothing else is looked at).</summary>
    public static bool IsWsnd(ReadOnlySpan<byte> head) => head.Length >= BinaryAsset.HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(head) == Magic && BinaryAsset.IsContainer(head);

    /// <summary>
    /// The payload: the source file or the samples (<see cref="WsndInfo.Payload"/>), a slice of the file (no copy). Its checksum is verified.
    /// </summary>
    /// <exception cref="ContentException">The checksum of the block is not the one in the file.</exception>
    public ReadOnlyMemory<byte> ReadPayload() => _asset.ReadBlock(DataKind);

    // ---- Reading --------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the header, the table and <c>META</c> of a sound file and checks that its blocks are the ones its <c>META</c> asks for. The memory is kept, not copied.</summary>
    /// <param name="file">The whole file; it must not change while the result is used.</param>
    /// <param name="name">What the file is called in messages.</param>
    /// <exception cref="ContentException">The file is not a sound this engine reads, or is damaged in any way.</exception>
    public static WsndFile Read(ReadOnlyMemory<byte> file, string name = "file") => FromContainer(BinaryAsset.Read(file, name, Magic));

    /// <summary>The sound in a container that was read already (the magic must be <c>WSND</c>).</summary>
    /// <exception cref="ContentException">It is not a sound this engine reads.</exception>
    public static WsndFile FromContainer(BinaryAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        string name = asset.Name;
        if (asset.Magic != Magic)
        {
            throw Wrong(name, $"is a '{asset.MagicName}' file, not a 'WSND' one");
        }

        if (asset.FormatVersion != FormatVersion)
        {
            throw Wrong(name, asset.FormatVersion > FormatVersion
                ? $"is sound version {asset.FormatVersion}; this engine reads version {FormatVersion}. Update the engine, or import it again with this one"
                : $"is sound version {asset.FormatVersion}, which is not one this engine reads. Import it again");
        }

        ReadOnlySpan<byte> meta = asset.Meta.Span;
        if (meta.Length != MetaSize)
        {
            throw Wrong(name, $"has a META of {meta.Length} bytes; version {FormatVersion} has {MetaSize}");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(meta[30..]) != 0 || BinaryPrimitives.ReadUInt64LittleEndian(meta[32..]) != 0)
        {
            throw Wrong(name, "has something in the reserved part of its META");
        }

        var info = new WsndInfo
        {
            SampleRate = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(meta)),
            Frames = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(meta[4..])),
            LoopStart = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(meta[8..])),
            LoopEnd = ToInt(BinaryPrimitives.ReadUInt32LittleEndian(meta[12..])),
            LoudnessLufs = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(meta[16..])),
            Peak = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(meta[20..])),
            Flags = (WsndTraits)BinaryPrimitives.ReadUInt32LittleEndian(meta[24..]),
            Channels = meta[28],
            Payload = (WsndPayload)meta[29],
        };
        if (info.Check() is { } problem)
        {
            throw Wrong(name, "is not a sound this engine reads: it " + problem);
        }

        if ((uint)info.Flags != asset.Flags)
        {
            throw Wrong(name, "has flags in its header that are not the flags of its META");
        }

        if (asset.Blocks.Count != 2)
        {
            throw Wrong(name, $"has {asset.Blocks.Count} blocks; a sound has 2 (META and DATA)");
        }

        BinaryBlock data = asset.Blocks[1];
        if (data.Kind != DataKind)
        {
            throw Wrong(name, $"has block '{data.KindName}' where 'DATA' belongs");
        }

        if (data.Codec != BlockCodec.None || data.Flags != 0 || data.AlignmentLog2 < BinaryAsset.PageAlignmentLog2)
        {
            throw Wrong(name, $"has a DATA block that is compressed, has flags, or is aligned to less than {1 << BinaryAsset.PageAlignmentLog2} bytes");
        }

        if (info.Payload == WsndPayload.Pcm16 ? data.RawSize != info.PcmBytes : data.RawSize < 1)
        {
            throw Wrong(name, info.Payload == WsndPayload.Pcm16
                ? $"has a DATA block of {data.RawSize} bytes; {info.Frames} frames of {info.Channels} channels are {info.PcmBytes}"
                : "has an empty DATA block");
        }

        return new WsndFile(asset, info);
    }

    private static int ToInt(uint value) => value > int.MaxValue ? int.MaxValue : (int)value;

    private static ContentException Wrong(string name, string what) => new($"'{name}' {what}.");

    // ---- Writing --------------------------------------------------------------------------------------------------------------------

    /// <summary>The bytes of a sound file. The same sound makes the same bytes.</summary>
    /// <param name="info">The sound.</param>
    /// <param name="payload">The source file's bytes or the samples (<see cref="WsndInfo.Payload"/>); for samples exactly <see cref="WsndInfo.PcmBytes"/> of them.</param>
    /// <param name="options">The UID and the import hash; null for none.</param>
    /// <exception cref="ArgumentException">The sound cannot be a file, or the payload has the wrong size.</exception>
    public static byte[] Write(WsndInfo info, ReadOnlyMemory<byte> payload, WsndWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        options ??= new WsndWriteOptions();
        if (info.Check() is { } problem)
        {
            throw new ArgumentException("The sound " + problem + ".", nameof(info));
        }

        if (info.Payload == WsndPayload.Pcm16 ? payload.Length != info.PcmBytes : payload.Length == 0 || payload.Length > BinaryAsset.MaxBlockBytes)
        {
            throw new ArgumentException($"The payload has {payload.Length} bytes; {(info.Payload == WsndPayload.Pcm16 ? $"the samples are {info.PcmBytes}" : "a source file has 1 to " + BinaryAsset.MaxBlockBytes)}.", nameof(payload));
        }

        var writer = new BinaryAssetWriter(Magic, FormatVersion) { Flags = (uint)info.Flags, Uid = options.Uid };
        if (!options.ImportHash.IsEmpty)
        {
            writer.SetImportHash(options.ImportHash.Span);
        }

        writer.AddMeta(MetaBytes(info));
        writer.AddBlock(DataKind, payload);
        return writer.ToArray();
    }

    private static byte[] MetaBytes(WsndInfo info)
    {
        byte[] meta = new byte[MetaSize];
        BinaryPrimitives.WriteUInt32LittleEndian(meta, (uint)info.SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(4), (uint)info.Frames);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(8), (uint)info.LoopStart);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(12), (uint)info.LoopEnd);
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(16), BitConverter.SingleToInt32Bits(info.LoudnessLufs));
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(20), BitConverter.SingleToInt32Bits(info.Peak));
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(24), (uint)info.Flags);
        meta[28] = (byte)info.Channels;
        meta[29] = (byte)info.Payload;
        return meta; // 30 to 39 are reserved: zero
    }

    // ---- Dump -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Writes the <c>META</c> of a sound as <c>name = value</c> lines (the dumper that <c>--dump</c> uses for the magic <c>WSND</c>).</summary>
    public static void Dump(BinaryAsset asset, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(output);
        WsndFile file;
        try
        {
            file = FromContainer(asset);
        }
        catch (ContentException e)
        {
            output.WriteLine("invalid = " + Clean(e.Message));
            return;
        }

        WsndInfo info = file.Info;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"sample_rate = {info.SampleRate}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"channels = {info.Channels}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"frames = {info.Frames}"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"seconds = {info.Seconds:0.000}"));
        output.WriteLine(info.HasLoop ? string.Create(CultureInfo.InvariantCulture, $"loop = {info.LoopStart} to {info.LoopEnd}") : "loop = none");
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"loudness = {info.LoudnessLufs:0.0} LUFS"));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"peak = {info.Peak:0.0000}"));
        output.WriteLine($"stream = {(info.Streams ? "yes" : "no")}");
        output.WriteLine($"payload = {(info.Payload == WsndPayload.Pcm16 ? "pcm16 samples" : "source file")}");
        output.WriteLine($"flags = {(info.Flags == WsndTraits.None ? "none" : info.Flags.ToString().Replace(", ", " | ", StringComparison.Ordinal))}");
    }

    private static string Clean(string value)
    {
        var text = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            text.Append(char.IsControl(c) ? '?' : c);
        }

        return text.ToString();
    }
}
